using System.Collections.Concurrent;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>
/// Counts events per key inside a sliding time window, in memory.
///
/// In memory means per application instance: with several instances behind a load
/// balancer each one counts separately, so the effective limits multiply by the number
/// of instances, and counters are lost on restart. A shared store (for example Redis)
/// is needed before running more than one instance.
/// </summary>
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

    /// <summary>True when the key already has <paramref name="limit"/> events inside the window.</summary>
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

    /// <summary>Adds one event for the key.</summary>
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

    /// <summary>Counts the event if the limit allows it; otherwise reports how long to wait.</summary>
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

    // Keeps memory bounded: every so often, forget keys whose events have all expired.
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

/// <summary>How names typed by people are compared for limits and look-ups.</summary>
public static class Identifiers
{
    /// <summary>Sign-in name: surrounding whitespace and letter case do not matter.</summary>
    public static string Login(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// E-mail address: surrounding whitespace and letter case do not matter. Nothing else
    /// is rewritten (no provider-specific rules for dots or "+tags"), because guessing
    /// those wrongly would merge different people's addresses.
    /// </summary>
    public static string Email(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();
}

/// <summary>
/// The limits that protect sign-in, registration and the password check. All values come
/// from configuration (section "RateLimiting"); the numbers below are the approved
/// initial defaults.
/// </summary>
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

    /// <summary>
    /// Called before any password is checked, so a blocked caller costs no hashing.
    /// The answer depends only on what was typed and where it came from — never on whether
    /// the account exists — so it reveals nothing about accounts.
    /// </summary>
    public void EnsurePasswordCheckAllowed(string account, string address, bool countAttempt)
    {
        if (limiter.IsLimited(AddressFailures(address), FailuresPerAddress, LoginWindow, out var wait))
            throw Limited(wait, "address-failures");

        if (limiter.IsLimited(AccountFailures(account), FailuresPerAccount, LoginWindow, out wait))
            throw Limited(wait, "account-failures");

        // Also bounds repeated sign-ins with a correct password, each of which costs a hash.
        if (countAttempt && !limiter.TryConsume(AccountAttempts(account), AttemptsPerAccount, LoginWindow, out wait))
            throw Limited(wait, "account-attempts");
    }

    public void RecordFailedPassword(string account, string address)
    {
        limiter.Record(AccountFailures(account), LoginWindow);
        limiter.Record(AddressFailures(address), LoginWindow);
    }

    /// <summary>
    /// A correct password clears that account's failure count. The address count is left
    /// alone on purpose: one valid sign-in must not wipe out the record of someone else's
    /// guessing from the same network.
    /// </summary>
    public void RecordSuccessfulPassword(string account) => limiter.Reset(AccountFailures(account));

    public void EnsureRegistrationAllowedForEmail(string email)
    {
        if (!limiter.TryConsume("register:email:" + Identifiers.Email(email), RegistrationsPerEmail, RegistrationEmailWindow, out var wait))
            throw Limited(wait, "registration-email");
    }

    /// <summary>
    /// E-mailed links (verification, activation, recovery): a few requests per hour for the
    /// same address or account. Keyed on what was typed, so it behaves the same whether or
    /// not an account exists.
    /// </summary>
    public void EnsureLinkRequestAllowed(string kind, string key, int perHour)
    {
        if (!limiter.TryConsume($"link:{kind}:{key}", perHour, TimeSpan.FromHours(1), out var wait))
            throw Limited(wait, "link-" + kind);
    }

    /// <summary>
    /// For messages the system sends on its own (not requested by the recipient): quietly
    /// allows one per recipient per interval and drops the rest. Never an error to the
    /// caller. The check and the count are one step, so simultaneous attempts allow one.
    /// </summary>
    public bool TryAllowNotice(string kind, string key, TimeSpan interval) =>
        limiter.TryConsume($"notice:{kind}:{key}", 1, interval, out _);

    private AppException Limited(TimeSpan wait, string rule)
    {
        // Security event: which rule fired, nothing about who or what was typed.
        logger.LogWarning("Rate limit reached ({Rule}).", rule);
        return new AppException("RATE_LIMITED", "Too many attempts. Please try again later.", StatusCodes.Status429TooManyRequests)
        {
            RetryAfterSeconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))
        };
    }
}

/// <summary>
/// Password hashing is deliberately expensive (memory-hard). This caps how many hashes run
/// at the same time, so a burst of sign-ins queues briefly instead of exhausting memory.
/// It does not make hashing any weaker.
/// </summary>
public static class PasswordHashGate
{
    /// <summary>The most password hashes that may run at the same time.</summary>
    public static int Limit { get; } = Math.Max(2, Environment.ProcessorCount);

    private static readonly SemaphoreSlim Slots = new(Limit);
    private static readonly AsyncLocal<bool> HoldingSlot = new();
    private static int _active;
    private static int _peak;

    /// <summary>Highest number of hashes observed running at the same time (diagnostics and tests).</summary>
    public static int PeakConcurrentHashes => Volatile.Read(ref _peak);

    /// <summary>Waits (asynchronously) for a slot, then runs the work on the thread pool.</summary>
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

    /// <summary>
    /// Every Argon2 computation goes through here (see <see cref="Security"/>). Work started by
    /// <see cref="RunAsync{T}"/> already holds a slot; any other caller waits for one, so the bound
    /// holds for every path, including ones added later (PERF-04).
    /// </summary>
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
