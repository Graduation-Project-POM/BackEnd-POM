using System.Collections.Concurrent;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO2.Core.Interfaces;

namespace MIO2.Tests.Infrastructure;

/// <summary>Records emails instead of sending them. No SMTP connection is ever made.</summary>
public sealed class FakeEmailService : IEmailService
{
    public sealed record SentEmail(string To, string Subject, string Body);

    public ConcurrentQueue<SentEmail> Sent { get; } = new();

    /// <summary>The next N sends throw, as a mail server outage would. Nothing is recorded for them.</summary>
    public int FailuresToSimulate;

    public Task<bool> SendEmailAsync(string toEmail, string subject, string body)
    {
        if (Interlocked.Decrement(ref FailuresToSimulate) >= 0)
            throw new InvalidOperationException("Simulated mail failure");
        Interlocked.Exchange(ref FailuresToSimulate, 0);

        Sent.Enqueue(new SentEmail(toEmail, subject, body));
        return Task.FromResult(true);
    }

    public string AcceptedInMIOSubject() => "Accepted in PMO";

    public string AcceptedInMIOBody(string StudentName) => $"accepted:{StudentName}";

    public int CountTo(string email) => Sent.Count(e => e.To == email);

    /// <summary>
    /// Account e-mails are sent after the response, so tests wait for them. Returns the
    /// newest matching message, or null if none arrives in time.
    /// </summary>
    public async Task<SentEmail?> WaitForAsync(string to, string subjectContains, int expectedCount = 1, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var matches = Sent.Where(e => string.Equals(e.To, to, StringComparison.OrdinalIgnoreCase) &&
                                          e.Subject.Contains(subjectContains, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count >= expectedCount) return matches[^1];
            if (Environment.TickCount64 > deadline) return null;
            await Task.Delay(25);
        }
    }

    /// <summary>The single-use token inside the link of an account e-mail.</summary>
    public static string TokenIn(SentEmail email)
    {
        var match = System.Text.RegularExpressions.Regex.Match(email.Body, @"[?&]token=([A-Za-z0-9_\-]+)");
        return match.Success ? match.Groups[1].Value : throw new InvalidOperationException("The e-mail contains no link token.");
    }
}

/// <summary>Collects everything the application logs, so tests can check what is (not) written.</summary>
public sealed class CapturingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

    public void Dispose() { }

    private sealed class Sink(CapturingLoggerProvider owner, string category) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // The rendered message, the structured values and the full exception text.
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Select(p => $"{p.Key}={p.Value}"))
                : string.Empty;
            owner.Lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {values} {exception}");
        }
    }
}

/// <summary>In-memory stand-in for private S3 storage. No AWS call is ever made.</summary>
public sealed class FakeS3Service : IS3Service
{
    public const string BaseUrl = "https://fake-s3.test/";

    public ConcurrentDictionary<string, (byte[] Content, string ContentType)> Objects { get; } = new();

    /// <summary>When true every operation fails like an unavailable provider.</summary>
    public bool Fail { get; set; }

    public bool IsConfigured => true;

    private void Check()
    {
        if (Fail) throw new MediaStorageException(new InvalidOperationException("fake provider failure with internal detail"));
    }

    public Task PutPrivateObjectAsync(string key, Stream content, string contentType)
    {
        Check();
        using var buffer = new MemoryStream();
        content.CopyTo(buffer);
        Objects[key] = (buffer.ToArray(), contentType);
        return Task.CompletedTask;
    }

    public string CreateSignedReadUrl(string key, string contentType, TimeSpan lifetime)
    {
        Check();
        return $"{BaseUrl}{key}?X-Fake-Expires={(int)lifetime.TotalSeconds}&X-Fake-Signature=read";
    }

    /// <summary>Every key an upload link was issued for, with its lifetime.</summary>
    public ConcurrentQueue<(string Key, TimeSpan Lifetime)> UploadLinks { get; } = new();

    public string CreateSignedUploadUrl(string key, string contentType, TimeSpan lifetime)
    {
        Check();
        UploadLinks.Enqueue((key, lifetime));
        return $"{BaseUrl}{key}?X-Fake-Expires={(int)lifetime.TotalSeconds}&X-Fake-Signature=put";
    }

    public Task<S3ObjectInfo?> GetObjectInfoAsync(string key)
    {
        Check();
        return Task.FromResult(Objects.TryGetValue(key, out var o) ? new S3ObjectInfo(o.Content.LongLength, o.ContentType) : null);
    }

    /// <summary>Called right after an object was read: lets a test replace the object between
    /// the backend's read and anything the backend does next (time-of-check/time-of-use).</summary>
    public Action<string>? AfterRead { get; set; }

    public Task<byte[]> ReadObjectPrefixAsync(string key, int count)
    {
        Check();
        if (!Objects.TryGetValue(key, out var o)) throw new MediaStorageException();
        var bytes = o.Content.Take(count).ToArray();
        AfterRead?.Invoke(key);
        return Task.FromResult(bytes);
    }
}

/// <summary>
/// Test-only stand-in for a future direct-upload mechanism whose size limit is enforced before
/// storage (AWS-D6). Used only by the fake-S3 hosts that exercise the staging, verification and
/// replacement protections; the application itself never registers it.
/// </summary>
public sealed class EnforcedDirectUploadPolicyForTests : MIO.Infrastructure.Media.IDirectUploadPolicy
{
    public bool PreStorageSizeLimitEnforced => true;
}
