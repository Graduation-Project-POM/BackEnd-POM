using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Settings;
using MIO.Infrastructure.Services;
using MIO2.Core.Interfaces;

namespace MIO.Infrastructure.Media;

public sealed record UploadResult(Guid Id, string FileKey, string Url, string ContentType, long SizeBytes);

/// <summary>
/// Uploads, ownership and references (Phase 5b).
///
/// * Upload: content is inspected (ImageInspector), the storage key is generated here, the
///   bytes go to the single configured provider (no fallback), and an Uploads row records
///   owner, provider, detected type and size.
/// * Quotas (OD-68): every attempt counts against an in-memory limiter (per application
///   instance, reset by a restart); stored files are additionally counted from the Uploads
///   table under a per-user database lock, which survives restarts and holds across
///   instances that share the database.
/// * References: a record may only store an upload the caller owns, of the right purpose,
///   and an upload is bound to the first kind of record it is attached to.
/// </summary>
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

    // ── Upload ──────────────────────────────────────────────────────────────

    /// <summary>Counts one attempt for the user, whatever its outcome (abuse protection for failed uploads).</summary>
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

        // OD-79a: only the sanitized bytes are ever stored; type and size describe them.
        content = Sanitize(content, info);
        var upload = NewUpload(userId, purpose, info.ContentType, info.Extension, content.LongLength, verified: true);

        // Authoritative checks (the earlier ones in BeginUploadAsync were preliminary): count and
        // insert under one lock per user, so simultaneous uploads cannot pass the quota; the
        // account row stays update-locked until commit, so a deactivation or deletion either
        // waits for this upload or is seen by it. Parsing and sanitizing happened before any lock.
        // The file is written while the locks are held on purpose: writing it earlier would let
        // refused requests (over quota, deactivated, deleted) leave files behind. A failed write
        // leaves no row, and a failed insert leaves only an unreferenced private file (report-only).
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

    /// <summary>
    /// OD-79a: removes metadata structurally (<see cref="ImageSanitizer"/>), then inspects the
    /// result again with the same limits. The result must be the same image (format, content
    /// type, dimensions, frames) and within the size limit; anything else is refused with the
    /// generic INVALID_IMAGE answer and nothing is stored — there is no fallback to the original.
    /// </summary>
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

    /// <summary>
    /// OD-75d: a write that may attach the caller's media, or that creates records referring to
    /// the caller, is serialized with the deletion of the caller's account: it takes the same
    /// per-account lock as uploads and account deletion, then confirms the account still exists
    /// and is active. Either the write commits first (and the deletion then preserves the
    /// result and clears ownership) or the deletion commits first (and the write is refused with
    /// 401 SESSION_REVOKED) — never a foreign-key failure half-way. Joins the current
    /// transaction if there is one (returns null); otherwise starts one the caller commits.
    /// </summary>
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

    /// <summary>
    /// OD-15: a write that creates protected records for other accounts (e.g. adding students
    /// to a group) takes the same per-account write lock as account deletion, for every
    /// affected account, in ascending order (so two such writes cannot deadlock; a deletion
    /// only ever holds one of these locks). Requires the caller's transaction.
    /// </summary>
    public async Task LockAccountWritesAsync(IEnumerable<int> userIds)
    {
        foreach (var userId in userIds.Distinct().Order())
            await LockUserUploadsAsync(userId);
    }

    /// <summary>
    /// Called under <see cref="LockUserUploadsAsync"/>, which account deletion also takes: an
    /// account deleted or deactivated while its request was in flight cannot gain an upload.
    /// </summary>
    public async Task EnsureActiveOwnerAsync(int userId)
    {
        // P5-Fix: the account row is read with an update lock held until the transaction ends,
        // so a deactivation (which updates this row under the account lock) waits until this
        // write has committed, and a write that starts after the deactivation sees it. Update
        // locks, not shared ones: a later update of the same row by this transaction (profile
        // edit) cannot deadlock with a waiting deactivation.
        var active = await db.Database.SqlQuery<int>(
            $"SELECT 1 AS Value FROM Users WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE Id = {userId} AND IsActive = 1")
            .ToListAsync();
        if (active.Count == 0)
            throw new AppException("SESSION_REVOKED", "Your session is no longer valid.", StatusCodes.Status401Unauthorized);
    }

    /// <summary>
    /// P5-Fix: the cheap refusals of an upload, before its body is read. Authentication,
    /// role and the active-session check have already run (middleware); the declared length was
    /// checked by <c>UploadReader.RejectDeclaredOversize</c>. Then: the attempt limiter (OD-68),
    /// the account is still active, and a preliminary stored-file quota check without a lock.
    /// The quota and the account are checked again, authoritatively and under the locks, right
    /// before the file is stored (<see cref="UploadImageAsync"/>): this check only avoids reading,
    /// inspecting and sanitizing a file that would certainly be refused.
    /// </summary>
    public async Task BeginUploadAsync(int userId)
    {
        CountAttempt(userId);
        if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsActive))
            throw new AppException("SESSION_REVOKED", "Your session is no longer valid.", StatusCodes.Status401Unauthorized);
        await EnsureStoredQuotaAsync(userId);
    }

    /// <summary>
    /// Durable quota, counted over the uploads the account currently owns. Uploads of a deleted
    /// account have no owner, so they never count against another account, even one that were
    /// ever to receive the same numeric identifier.
    /// </summary>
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

    // ── References ──────────────────────────────────────────────────────────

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

    /// <summary>
    /// Turns what a client sent for an image field into what may be stored.
    /// <list type="bullet">
    /// <item>empty → no image;</item>
    /// <item>the record's current value, or a delivery link of the current image → unchanged
    /// (editing other fields never requires a new upload; legacy values are kept as they are);</item>
    /// <item>a fileKey of an upload the caller owns, with the purpose for this kind of record,
    /// not bound to another kind of record → that upload (bound to this kind);</item>
    /// <item>anything else (external URLs, storage paths, someone else's upload, unknown or
    /// unconfirmed uploads) → 400 INVALID_MEDIA_REFERENCE.</item>
    /// </list>
    /// </summary>
    public async Task<string?> ResolveAsync(string? submitted, string? current, string kind, int callerUserId)
    {
        if (string.IsNullOrWhiteSpace(submitted)) return null;
        if (IsUnchanged(submitted, current)) return current;

        if (!TryParseFileKey(submitted.Trim(), out var id)) throw InvalidReference();

        var requiredPurpose = MediaAttachKind.RequiredPurpose(kind);
        var now = time.GetUtcNow().UtcDateTime;
        // One statement: ownership, purpose, confirmation and the kind binding are checked and
        // the binding set atomically, so two requests cannot bind one file to two kinds.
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

    /// <summary>The submitted value is the record's current value or a delivery link of it.</summary>
    public static bool IsUnchanged(string? submitted, string? current)
    {
        if (string.IsNullOrWhiteSpace(submitted) || string.IsNullOrEmpty(current)) return false;
        var value = submitted.Trim();
        return string.Equals(value, current, StringComparison.Ordinal) || IsLinkToCurrent(value, current);
    }

    /// <summary>A delivery link (local or S3) that points at the record's current upload.</summary>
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

    // ── Delivery ────────────────────────────────────────────────────────────

    /// <summary>
    /// Delivery links for stored values, for a response the caller is already authorised to
    /// receive. Only confirmed uploads of the active provider whose binding is one of the
    /// allowed kinds get a link; legacy and unknown values get none.
    /// </summary>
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
