using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Settings;
using MIO.Infrastructure.Services;
using MIO.Core.Interfaces;

namespace MIO.Infrastructure.Media;

public sealed record UploadResult(Guid Id, string FileKey, string Url, string ContentType, long SizeBytes);

public sealed partial class MediaService(
    AppDbContext db,
    IMediaStorage storage,
    MediaOptions options,
    AttemptLimiter limiter,
    TimeProvider time,
    ILogger<MediaService> logger)
{
    public MediaOptions Options => options;

    public static AppException InvalidReference() => new("INVALID_MEDIA_REFERENCE",
        "The image reference is not valid. Upload the image first and use the fileKey returned by the upload.",
        StatusCodes.Status400BadRequest);

    public static AppException StorageUnavailable() => new("MEDIA_STORAGE_UNAVAILABLE",
        "The file could not be stored right now. Please try again later.",
        StatusCodes.Status503ServiceUnavailable);

    public void CountAttempt(int userId)
    {
        if (!limiter.TryConsume($"upload-hour:{userId}", options.UploadsPerHour, TimeSpan.FromHours(1), out var retryHour))
            throw RateLimited(retryHour);
        if (!limiter.TryConsume($"upload-day:{userId}", options.UploadsPerDay, TimeSpan.FromDays(1), out var retryDay))
            throw RateLimited(retryDay);
    }

    private static AppException RateLimited(TimeSpan retryAfter) => new("UPLOAD_RATE_LIMITED",
        "You have uploaded too many files. Please wait before uploading again.", StatusCodes.Status429TooManyRequests)
    {
        RetryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)),
    };

    public async Task<UploadResult> UploadImageAsync(byte[] content, string? fileName, string? declaredContentType, string purpose, int userId)
    {
        if (purpose is not (MediaPurpose.Content or MediaPurpose.ProfileImage or MediaPurpose.Gallery))
            throw new AppException("INVALID_MEDIA_PURPOSE", "Unknown upload purpose.", StatusCodes.Status400BadRequest);
        if (content.Length == 0)
            throw new AppException("FILE_EMPTY", "The file is empty.", StatusCodes.Status400BadRequest);
        if (content.LongLength > options.MaxImageBytes)
            throw new AppException("FILE_TOO_LARGE", "The image is too large.", StatusCodes.Status413PayloadTooLarge);

        var info = Inspect(content);
        if (!ImageInspector.ExtensionMatches(info.Format, Path.GetExtension(fileName ?? string.Empty)))
            throw new AppException("UNSUPPORTED_MEDIA_TYPE", "The file name extension does not match the image content.", StatusCodes.Status400BadRequest);
        if (!ImageInspector.ContentTypeMatches(info, declaredContentType))
            throw new AppException("UNSUPPORTED_MEDIA_TYPE", "The declared content type does not match the image content.", StatusCodes.Status400BadRequest);

        content = Sanitize(content, info);
        var upload = NewUpload(userId, purpose, info.ContentType, info.Extension, content.LongLength, verified: true);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockUserUploadsAsync(userId);
        await EnsureActiveOwnerAsync(userId);
        await EnsureStoredQuotaAsync(userId);
        try
        {
            await storage.SaveAsync(upload.StorageKey, content, upload.ContentType);
        }
        catch (MediaStorageException ex)
        {
            logger.LogWarning(ex, "Storing an upload failed ({Provider}).", storage.Provider);
            throw StorageUnavailable();
        }
        db.Uploads.Add(upload);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        logger.LogInformation("User {UserId} uploaded file {UploadId} ({ContentType}, {Size} bytes).",
            userId, upload.Id, upload.ContentType, upload.SizeBytes);
        return new UploadResult(upload.Id, upload.Id.ToString("N"), CreateLink(upload) ?? string.Empty, upload.ContentType, upload.SizeBytes);
    }

    public ImageInfo Inspect(byte[] content)
    {
        try
        {
            return ImageInspector.Inspect(content, options);
        }
        catch (ImageInspector.InvalidImageException ex)
        {
            throw new AppException(ex.Code, ex.Message, StatusCodes.Status400BadRequest);
        }
    }

    public byte[] Sanitize(byte[] content, ImageInfo info)
    {
        try
        {
            var clean = ImageSanitizer.Sanitize(content, info);
            var again = ImageInspector.Inspect(clean, options);
            if (again != info) throw new ImageInspector.InvalidImageException("INVALID_IMAGE", "changed");
            if (clean.LongLength > options.MaxImageBytes)
                throw new AppException("FILE_TOO_LARGE", "The image is too large.", StatusCodes.Status413PayloadTooLarge);
            return clean;
        }
        catch (Exception ex) when (ex is ImageInspector.InvalidImageException or IndexOutOfRangeException
                                       or ArgumentOutOfRangeException or ArgumentException or OverflowException)
        {
            logger.LogWarning("Image metadata could not be removed safely ({Format}); upload refused.", info.Format);
            throw new AppException("INVALID_IMAGE", "The file is not a complete, valid image.", StatusCodes.Status400BadRequest);
        }
    }

    public MediaUpload NewUpload(int userId, string purpose, string contentType, string extension, long size, bool verified)
    {
        var id = Guid.NewGuid();
        var now = time.GetUtcNow().UtcDateTime;
        var folder = purpose switch
        {
            MediaPurpose.ProfileImage => "profile",
            MediaPurpose.Gallery => "gallery",
            _ => "content",
        };
        var relative = $"{folder}/{now:yyyy}/{now:MM}/{id:N}{extension}";
        return new MediaUpload
        {
            Id = id,
            OwnerUserId = userId,
            UploadedByUserId = userId,
            Provider = storage.Provider,
            StorageKey = storage.Provider == MediaProvider.S3 ? options.S3PrivatePrefix + relative : relative,
            Purpose = purpose,
            ContentType = contentType,
            SizeBytes = size,
            CreatedAt = now,
            VerifiedAt = verified ? now : null,
        };
    }

    public async Task LockUserUploadsAsync(int userId)
    {
        var resource = $"pmo:uploads:{userId}";
        await db.Database.ExecuteSqlInterpolatedAsync($@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
IF @result < 0 THROW 51000, 'Could not acquire the upload lock.', 1;");
    }

    public async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginOwnerWriteAsync(int userId)
    {
        var transaction = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        try
        {
            await LockUserUploadsAsync(userId);
            await EnsureActiveOwnerAsync(userId);
            return transaction;
        }
        catch
        {
            if (transaction != null) await transaction.DisposeAsync();
            throw;
        }
    }

    public async Task LockAccountWritesAsync(IEnumerable<int> userIds)
    {
        foreach (var userId in userIds.Distinct().Order())
            await LockUserUploadsAsync(userId);
    }

    public async Task EnsureActiveOwnerAsync(int userId)
    {
        var active = await db.Database.SqlQuery<int>(
            $"SELECT 1 AS Value FROM Users WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE Id = {userId} AND IsActive = 1")
            .ToListAsync();
        if (active.Count == 0)
            throw new AppException("SESSION_REVOKED", "Your session is no longer valid.", StatusCodes.Status401Unauthorized);
    }

    public async Task BeginUploadAsync(int userId)
    {
        CountAttempt(userId);
        if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsActive))
            throw new AppException("SESSION_REVOKED", "Your session is no longer valid.", StatusCodes.Status401Unauthorized);
        await EnsureStoredQuotaAsync(userId);
    }

    public async Task EnsureStoredQuotaAsync(int userId)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var hourAgo = now.AddHours(-1);
        var dayAgo = now.AddDays(-1);
        var recent = await db.Uploads.AsNoTracking()
            .Where(u => u.OwnerUserId == userId && u.CreatedAt > dayAgo)
            .Select(u => u.CreatedAt)
            .ToListAsync();
        var lastHour = recent.Where(c => c > hourAgo).OrderBy(c => c).ToList();
        if (lastHour.Count >= options.UploadsPerHour)
            throw RateLimited(lastHour[^options.UploadsPerHour].AddHours(1) - now);
        if (recent.Count >= options.UploadsPerDay)
            throw RateLimited(recent.OrderBy(c => c).ToList()[^options.UploadsPerDay].AddDays(1) - now);
    }

    [GeneratedRegex("^[0-9a-fA-F]{32}$")]
    private static partial Regex CompactId();

    [GeneratedRegex("[0-9a-fA-F]{32}")]
    private static partial Regex AnyCompactId();

    public static bool TryParseFileKey(string? value, out Guid id)
    {
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();
        if (CompactId().IsMatch(v)) return Guid.TryParseExact(v, "N", out id);
        return v.Length == 36 && Guid.TryParseExact(v, "D", out id);
    }

    public async Task<string?> ResolveAsync(string? submitted, string? current, string kind, int callerUserId)
    {
        if (string.IsNullOrWhiteSpace(submitted)) return null;
        if (IsUnchanged(submitted, current)) return current;

        if (!TryParseFileKey(submitted.Trim(), out var id)) throw InvalidReference();

        var requiredPurpose = MediaAttachKind.RequiredPurpose(kind);
        var now = time.GetUtcNow().UtcDateTime;
        var bound = await db.Uploads
            .Where(u => u.Id == id && u.OwnerUserId == callerUserId && u.Purpose == requiredPurpose &&
                        u.VerifiedAt != null && u.Provider == storage.Provider &&
                        (u.AttachedKind == null || u.AttachedKind == kind))
            .ExecuteUpdateAsync(u => u
                .SetProperty(x => x.AttachedKind, kind)
                .SetProperty(x => x.FirstAttachedAt, x => x.FirstAttachedAt ?? now));
        if (bound != 1) throw InvalidReference();
        return id.ToString("N");
    }

    public static bool IsUnchanged(string? submitted, string? current)
    {
        if (string.IsNullOrWhiteSpace(submitted) || string.IsNullOrEmpty(current)) return false;
        var value = submitted.Trim();
        return string.Equals(value, current, StringComparison.Ordinal) || IsLinkToCurrent(value, current);
    }

    private static bool IsLinkToCurrent(string value, string? current)
    {
        if (current == null || !CompactId().IsMatch(current)) return false;
        if (!(value.StartsWith("/media/", StringComparison.Ordinal) ||
              value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
              value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            return false;
        var path = value.Split('?', 2)[0];
        var ids = AnyCompactId().Matches(path).Select(m => m.Value).ToList();
        return ids.Count == 1 && string.Equals(ids[0], current, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyDictionary<string, (MediaUpload Upload, string? Link)>> LoadAsync(IEnumerable<string> values)
    {
        var ids = new HashSet<Guid>();
        foreach (var v in values)
            if (v.Length == 32 && TryParseFileKey(v, out var id)) ids.Add(id);
        if (ids.Count == 0) return new Dictionary<string, (MediaUpload, string?)>();

        var uploads = await db.Uploads.AsNoTracking()
            .Where(u => ids.Contains(u.Id) && u.VerifiedAt != null)
            .ToListAsync();
        return uploads.ToDictionary(u => u.Id.ToString("N"), u => (u, CreateLink(u)), StringComparer.OrdinalIgnoreCase);
    }

    public string? CreateLink(MediaUpload upload)
    {
        if (upload.Provider != storage.Provider || upload.VerifiedAt == null) return null;
        try
        {
            return storage.CreateReadLink(upload);
        }
        catch (MediaStorageException ex)
        {
            logger.LogWarning(ex, "Creating a delivery link failed for upload {UploadId}.", upload.Id);
            return null;
        }
    }
}
