using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using MIO.Core.Settings;
using MIO2.Core.Interfaces;

namespace MIO2.Infrastructure.Services
{
    /// <summary>
    /// Private S3 storage (see IS3Service). Used only when Media:Provider is "S3", which the
    /// start-up validation allows only after the owner has verified the bucket policy
    /// for the private prefix (OD-70). No object is ever made public or deleted here.
    /// </summary>
    public class S3Service : IS3Service
    {
        private readonly S3Settings _settings;
        private readonly ILogger<S3Service> _logger;
        private readonly Lazy<IAmazonS3> _s3;
        private readonly TimeProvider _time;

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_settings.AccessKey) &&
            !string.IsNullOrWhiteSpace(_settings.SecretKey) &&
            !string.IsNullOrWhiteSpace(_settings.BucketName) &&
            !string.IsNullOrWhiteSpace(_settings.Region) &&
            !_settings.AccessKey.StartsWith("dummy", StringComparison.OrdinalIgnoreCase) &&
            !_settings.SecretKey.StartsWith("dummy", StringComparison.OrdinalIgnoreCase);

        public S3Service(IOptions<S3Settings> options, ILogger<S3Service> logger, TimeProvider time)
        {
            _time = time;
            _settings = options.Value;
            _logger = logger;
            // Created on first use only, so a host without AWS settings never builds a client.
            _s3 = new Lazy<IAmazonS3>(() => new AmazonS3Client(
                _settings.AccessKey, _settings.SecretKey, Amazon.RegionEndpoint.GetBySystemName(_settings.Region)));
        }

        private void EnsureConfigured()
        {
            if (!IsConfigured) throw new MediaStorageException();
        }

        public async Task PutPrivateObjectAsync(string key, Stream content, string contentType)
        {
            EnsureConfigured();
            try
            {
                await _s3.Value.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = _settings.BucketName,
                    Key = key,
                    InputStream = content,
                    ContentType = contentType,
                    AutoCloseStream = false,
                    ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256,
                    // No CannedACL: the object is private to the bucket owner.
                });
            }
            catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or HttpRequestException or IOException)
            {
                _logger.LogWarning(ex, "Private S3 upload failed.");
                throw new MediaStorageException(ex);
            }
        }

        public string CreateSignedReadUrl(string key, string contentType, TimeSpan lifetime)
        {
            EnsureConfigured();
            var seconds = (int)lifetime.TotalSeconds;
            var request = new GetPreSignedUrlRequest
            {
                BucketName = _settings.BucketName,
                Key = key,
                Verb = HttpVerb.GET,
                Protocol = Protocol.HTTPS,
                Expires = ExpiresAt(_time, lifetime),
            };
            request.ResponseHeaderOverrides.ContentType = contentType;
            request.ResponseHeaderOverrides.ContentDisposition = "inline";
            request.ResponseHeaderOverrides.CacheControl = $"private, max-age={seconds}";
            return Sign(request);
        }

        public string CreateSignedUploadUrl(string key, string contentType, TimeSpan lifetime)
        {
            EnsureConfigured();
            return Sign(new GetPreSignedUrlRequest
            {
                BucketName = _settings.BucketName,
                Key = key,
                Verb = HttpVerb.PUT,
                Protocol = Protocol.HTTPS,
                Expires = ExpiresAt(_time, lifetime),
                ContentType = contentType,
            });
        }

        // BUG-20: link expiry is measured on the application clock (TimeProvider), in UTC.
        public static DateTime ExpiresAt(TimeProvider time, TimeSpan lifetime) => time.GetUtcNow().UtcDateTime.Add(lifetime);

        private string Sign(GetPreSignedUrlRequest request)
        {
            try
            {
                return _s3.Value.GetPreSignedURL(request);
            }
            catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or ArgumentException)
            {
                _logger.LogWarning(ex, "Creating an S3 link failed.");
                throw new MediaStorageException(ex);
            }
        }

        public async Task<S3ObjectInfo?> GetObjectInfoAsync(string key)
        {
            EnsureConfigured();
            try
            {
                var meta = await _s3.Value.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _settings.BucketName, Key = key });
                return new S3ObjectInfo(meta.ContentLength, meta.Headers.ContentType);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or HttpRequestException or IOException)
            {
                _logger.LogWarning(ex, "Reading S3 object metadata failed.");
                throw new MediaStorageException(ex);
            }
        }

        public async Task<byte[]> ReadObjectPrefixAsync(string key, int count)
        {
            EnsureConfigured();
            try
            {
                using var response = await _s3.Value.GetObjectAsync(new GetObjectRequest
                {
                    BucketName = _settings.BucketName,
                    Key = key,
                    ByteRange = new ByteRange(0, count - 1),
                });
                using var buffer = new MemoryStream();
                await response.ResponseStream.CopyToAsync(buffer);
                return buffer.ToArray();
            }
            catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or HttpRequestException or IOException)
            {
                _logger.LogWarning(ex, "Reading an S3 object failed.");
                throw new MediaStorageException(ex);
            }
        }
    }
}
