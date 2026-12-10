namespace MIO.Core.Interfaces
{
    public sealed record S3ObjectInfo(long Size, string? ContentType);

    public interface IS3Service
    {
        bool IsConfigured { get; }

        Task PutPrivateObjectAsync(string key, Stream content, string contentType);
        string CreateSignedReadUrl(string key, string contentType, TimeSpan lifetime);
        string CreateSignedUploadUrl(string key, string contentType, TimeSpan lifetime);
        Task<S3ObjectInfo?> GetObjectInfoAsync(string key);
        Task<byte[]> ReadObjectPrefixAsync(string key, int count);
    }

    public sealed class MediaStorageException(Exception? inner = null)
        : Exception("The file storage is not available.", inner);
}
