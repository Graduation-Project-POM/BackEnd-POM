namespace MIO2.Core.Interfaces
{
    public sealed record S3ObjectInfo(long Size, string? ContentType);

    /// <summary>
    /// Private object storage in S3 (Phase 5, OD-70). Objects are written without public
    /// ACLs and read only through short-lived signed links created after the application
    /// has authorised the request. There is deliberately no public-URL, delete or
    /// "sign any key" operation. Provider errors are reported as MediaStorageException
    /// without the provider's message.
    /// </summary>
    public interface IS3Service
    {
        // False when AWS credentials are missing or still placeholders.
        bool IsConfigured { get; }

        Task PutPrivateObjectAsync(string key, Stream content, string contentType);
        string CreateSignedReadUrl(string key, string contentType, TimeSpan lifetime);
        string CreateSignedUploadUrl(string key, string contentType, TimeSpan lifetime);
        Task<S3ObjectInfo?> GetObjectInfoAsync(string key);
        Task<byte[]> ReadObjectPrefixAsync(string key, int count);
    }

    /// <summary>A storage provider failed. The message is generic; details are only logged.</summary>
    public sealed class MediaStorageException(Exception? inner = null)
        : Exception("The file storage is not available.", inner);
}
