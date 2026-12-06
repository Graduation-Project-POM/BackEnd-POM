using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using MIO.Core.Entities;
using MIO.Core.Settings;
using MIO2.Core.Interfaces;

namespace MIO.Infrastructure.Media;

/// <summary>Where uploaded bytes live. Exactly one provider is active (Media:Provider); there is no fallback.</summary>
public interface IMediaStorage
{
    string Provider { get; }
    Task SaveAsync(string storageKey, byte[] content, string contentType);
    /// <summary>A short-lived delivery link. Only called after the application has authorised access.</summary>
    string CreateReadLink(MediaUpload upload);
    /// <summary>True/false when it can be checked cheaply, null when it cannot be checked.</summary>
    Task<bool?> ExistsAsync(string storageKey);
}

/// <summary>
/// Signs local delivery links: HMAC-SHA256 over version, upload id, purpose and expiry.
/// The key is Media:SigningKey, or one derived from the JWT signing key (HKDF) so that no
/// further secret has to be provisioned. Links are never stored or logged.
/// </summary>
public sealed class MediaLinkSigner
{
    private readonly byte[] _key;

    public MediaLinkSigner(MediaOptions options, JwtOptions jwt)
    {
        _key = options.SigningKey is { } own
            ? SHA256.HashData(Encoding.UTF8.GetBytes(own))
            : HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(jwt.signingkey ?? string.Empty), 32,
                info: "pmo-media-link-v1"u8.ToArray());
    }

    public string Sign(Guid id, string purpose, long expiresUnix)
    {
        var payload = Encoding.UTF8.GetBytes($"pmo-media-v1|{id:N}|{purpose}|{expiresUnix}");
        return WebEncoders.Base64UrlEncode(HMACSHA256.HashData(_key, payload));
    }

    public bool Verify(Guid id, string purpose, long expiresUnix, string? signature)
    {
        if (string.IsNullOrEmpty(signature) || signature.Length > 64) return false;
        byte[] given;
        try { given = WebEncoders.Base64UrlDecode(signature); }
        catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"pmo-media-v1|{id:N}|{purpose}|{expiresUnix}"));
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }
}

/// <summary>
/// Files under a private directory outside wwwroot. Never served by static files; delivered
/// only by MediaController after a valid, unexpired signature has been presented.
/// </summary>
public sealed class LocalMediaStorage(MediaOptions options, IWebHostEnvironment env, MediaLinkSigner signer, TimeProvider time)
    : IMediaStorage
{
    public string Provider => MediaProvider.Local;

    public string Root { get; } = Path.GetFullPath(Path.IsPathRooted(options.LocalRoot)
        ? options.LocalRoot
        : Path.Combine(env.ContentRootPath, options.LocalRoot));

    /// <summary>Full path of a storage key, refusing anything that would leave the root.</summary>
    public string PathFor(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey) || storageKey.Contains("..") || Path.IsPathRooted(storageKey) || storageKey.Contains('\\'))
            throw new MediaStorageException();
        var full = Path.GetFullPath(Path.Combine(Root, storageKey.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSeparator = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            throw new MediaStorageException();
        return full;
    }

    public async Task SaveAsync(string storageKey, byte[] content, string contentType)
    {
        try
        {
            var path = PathFor(storageKey);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // CreateNew: an existing file is never overwritten.
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MediaStorageException(ex);
        }
    }

    public string CreateReadLink(MediaUpload upload)
    {
        var expires = time.GetUtcNow().Add(options.LinkLifetime).ToUnixTimeSeconds();
        var signature = signer.Sign(upload.Id, upload.Purpose, expires);
        return $"/media/{upload.Id:N}?exp={expires}&sig={signature}";
    }

    public Task<bool?> ExistsAsync(string storageKey)
    {
        try { return Task.FromResult<bool?>(File.Exists(PathFor(storageKey))); }
        catch (MediaStorageException) { return Task.FromResult<bool?>(false); }
    }
}

/// <summary>Private objects under Media:S3PrivatePrefix in the configured bucket (OD-70).</summary>
public sealed class S3MediaStorage(IS3Service s3, MediaOptions options) : IMediaStorage
{
    public string Provider => MediaProvider.S3;

    public Task SaveAsync(string storageKey, byte[] content, string contentType) =>
        s3.PutPrivateObjectAsync(storageKey, new MemoryStream(content, writable: false), contentType);

    public string CreateReadLink(MediaUpload upload) =>
        s3.CreateSignedReadUrl(upload.StorageKey, upload.ContentType, options.LinkLifetime);

    public async Task<bool?> ExistsAsync(string storageKey) => await s3.GetObjectInfoAsync(storageKey) != null;
}
