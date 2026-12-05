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
}

/// <summary>In-memory stand-in for S3. No AWS call is ever made.</summary>
public sealed class FakeS3Service : IS3Service
{
    public const string BaseUrl = "https://fake-s3.test/";

    public ConcurrentDictionary<string, string> Objects { get; } = new();

    public bool IsConfigured => true;

    public string GenerateSignedUrl(string fileKey) => BaseUrl + fileKey + "?signed=1";

    public (string fileKey, string preSignedUrl) CreateUploadURL(
        string fileName, string contentType, MediaCategory category, long size)
    {
        var key = $"fake/{Guid.NewGuid():N}{Path.GetExtension(fileName)}";
        return (key, BaseUrl + key + "?upload=1");
    }

    public Task<bool> IsMediaExists(string key) => Task.FromResult(Objects.ContainsKey(key));

    public string GetPublicUrl(string key) => BaseUrl + key;

    public Task<bool> DeleteMediaAsync(string key) => Task.FromResult(Objects.TryRemove(key, out _));

    public Task<string> UploadPublicAsync(Stream content, string key, string contentType)
    {
        Objects[key] = contentType;
        return Task.FromResult(GetPublicUrl(key));
    }
}
