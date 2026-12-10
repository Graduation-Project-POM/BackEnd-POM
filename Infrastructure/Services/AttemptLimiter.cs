using System.Collections.Concurrent;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

public sealed class AttemptLimiter(TimeProvider time)
{
    private sealed class Entry
    {
        public readonly Queue<DateTime> Hits = new();
        public TimeSpan Window;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _operations;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public bool IsLimited(string key, int limit, TimeSpan window, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (!_entries.TryGetValue(key, out var entry)) return false;

        lock (entry)
        {
            var now = Now;
            Trim(entry, now, window);
            if (entry.Hits.Count < limit) return false;
            retryAfter = entry.Hits.Peek() + window - now;
            return true;
        }
    }

    public void Record(string key, TimeSpan window)
    {
        var entry = _entries.GetOrAdd(key, _ => new Entry());
        lock (entry)
        {
            var now = Now;
            entry.Window = window;
            Trim(entry, now, window);
            entry.Hits.Enqueue(now);
        }
        SweepOccasionally();
    }

    public bool TryConsume(string key, int limit, TimeSpan window, out TimeSpan retryAfter)
    {
        var entry = _entries.GetOrAdd(key, _ => new Entry());
        lock (entry)
        {
            var now = Now;
            entry.Window = window;
            Trim(entry, now, window);
            if (entry.Hits.Count >= limit)
            {
                retryAfter = entry.Hits.Peek() + window - now;
                return false;
            }
            entry.Hits.Enqueue(now);
        }
        retryAfter = TimeSpan.Zero;
        SweepOccasionally();
        return true;
    }

    public void Reset(string key) => _entries.TryRemove(key, out _);

    private static void Trim(Entry entry, DateTime now, TimeSpan window)
    {
        while (entry.Hits.Count > 0 && entry.Hits.Peek() + window <= now)
            entry.Hits.Dequeue();
    }

    private void SweepOccasionally()
    {
        if (Interlocked.Increment(ref _operations) % 512 != 0) return;

        var now = Now;
        foreach (var pair in _entries)
        {
            lock (pair.Value)
            {
                Trim(pair.Value, now, pair.Value.Window);
                if (pair.Value.Hits.Count == 0)
                    _entries.TryRemove(pair);
            }
        }
    }
}

public static class Identifiers
{
    public static string Login(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

    public static string Email(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();
}

public sealed class AccountThrottle(AttemptLimiter limiter, IConfiguration configuration, ILogger<AccountThrottle> logger)
{
    private int Int(string key, int fallback) => Math.Max(1, configuration.GetValue("RateLimiting:" + key, fallback));

    private TimeSpan LoginWindow => TimeSpan.FromMinutes(Int("Login:WindowMinutes", 15));
    private int FailuresPerAccount => Int("Login:FailuresPerAccount", 10);
    private int FailuresPerAddress => Int("Login:FailuresPerAddress", 50);
    private int AttemptsPerAccount => Int("Login:AttemptsPerAccount", 20);
    private TimeSpan RegistrationEmailWindow => TimeSpan.FromMinutes(Int("Registration:PerEmailWindowMinutes", 60));
    private int RegistrationsPerEmail => Int("Registration:PerEmailLimit", 3);

    private static string AccountFailures(string account) => "login-fail:account:" + account;
    private static string AddressFailures(string address) => "login-fail:address:" + address;
    private static string AccountAttempts(string account) => "login-try:account:" + account;

    public void EnsurePasswordCheckAllowed(string account, string address, bool countAttempt)
    {
        if (limiter.IsLimited(AddressFailures(address), FailuresPerAddress, LoginWindow, out var wait))
            throw Limited(wait, "address-failures");

        if (limiter.IsLimited(AccountFailures(account), FailuresPerAccount, LoginWindow, out wait))
            throw Limited(wait, "account-failures");

        if (countAttempt && !limiter.TryConsume(AccountAttempts(account), AttemptsPerAccount, LoginWindow, out wait))
            throw Limited(wait, "account-attempts");
    }

    public void RecordFailedPassword(string account, string address)
    {
        limiter.Record(AccountFailures(account), LoginWindow);
        limiter.Record(AddressFailures(address), LoginWindow);
    }

    public void RecordSuccessfulPassword(string account) => limiter.Reset(AccountFailures(account));

    public void EnsureRegistrationAllowedForEmail(string email)
    {
        if (!limiter.TryConsume("register:email:" + Identifiers.Email(email), RegistrationsPerEmail, RegistrationEmailWindow, out var wait))
            throw Limited(wait, "registration-email");
    }

    public void EnsureLinkRequestAllowed(string kind, string key, int perHour)
    {
        if (!limiter.TryConsume($"link:{kind}:{key}", perHour, TimeSpan.FromHours(1), out var wait))
            throw Limited(wait, "link-" + kind);
    }

    public bool TryAllowNotice(string kind, string key, TimeSpan interval) =>
        limiter.TryConsume($"notice:{kind}:{key}", 1, interval, out _);

    private AppException Limited(TimeSpan wait, string rule)
    {
        logger.LogWarning("Rate limit reached ({Rule}).", rule);
        return new AppException("RATE_LIMITED", "Too many attempts. Please try again later.", StatusCodes.Status429TooManyRequests)
        {
            RetryAfterSeconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))
        };
    }
}

public static class PasswordHashGate
{
    public static int Limit { get; } = Math.Max(2, Environment.ProcessorCount);

    private static readonly SemaphoreSlim Slots = new(Limit);
    private static readonly AsyncLocal<bool> HoldingSlot = new();
    private static int _active;
    private static int _peak;

    public static int PeakConcurrentHashes => Volatile.Read(ref _peak);

    public static async Task<T> RunAsync<T>(Func<T> work)
    {
        await Slots.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                HoldingSlot.Value = true;
                return work();
            });
        }
        finally
        {
            Slots.Release();
        }
    }

    internal static T Hash<T>(Func<T> compute)
    {
        var acquired = false;
        if (!HoldingSlot.Value)
        {
            Slots.Wait();
            acquired = true;
        }
        var now = Interlocked.Increment(ref _active);
        int peak;
        while (now > (peak = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, now, peak) != peak) { }
        try
        {
            return compute();
        }
        finally
        {
            Interlocked.Decrement(ref _active);
            if (acquired) Slots.Release();
        }
    }
}
