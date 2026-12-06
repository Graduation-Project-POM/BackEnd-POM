using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO.Core.Settings;
using MIO.Infrastructure;
using MIO.Infrastructure.Media;
using MIO2.Core.DTOs.GalleryDtos;
using MIO2.Core.Entities;
using MIO2.Core.Interfaces;

namespace MIO2.Infrastructure.Services
{
    /// <summary>
    /// Gallery (OD-16 repaired and retained; OD-74 visibility; OD-76 direct uploads; OD-77).
    ///
    /// * Only files uploaded for the gallery (purpose Gallery, owned by the calling
    ///   administrator) can be added; profile, problem, solution and comment files can never
    ///   be reached through it (an upload is bound to a single kind).
    /// * Public (anonymous, students, trainers): published, non-removed records only.
    ///   Administrators: every non-removed record. Anything else is the same 404.
    /// * Publishing needs a verified, registered gallery upload; legacy values are never
    ///   published. Publication state and audit change only through conditional updates.
    /// * Removing hides and unpublishes; the record, its identifier and the file are kept.
    /// * Direct (S3) uploads go to a staging key. Verification reads the staging object once,
    ///   checks those bytes and the server itself writes exactly those bytes to the final key,
    ///   which no upload link ever targets — a reused upload link cannot replace verified content.
    /// * New gallery videos are not accepted: no video upload policy is approved.
    /// * AWS-D6: direct uploads are unavailable — no link is issued and no pending direct upload
    ///   is completed — until the storage service enforces the size limit before storing
    ///   (<see cref="IDirectUploadPolicy"/>). Uploads through the application are unaffected.
    /// </summary>
    public class GalleryServices(
        AppDbContext db,
        ICurrentUserService currentUser,
        MediaService media,
        IMediaStorage storage,
        IS3Service s3,
        TimeProvider time,
        IDirectUploadPolicy directUploads) : IGalleryService
    {
        private static readonly string[] ImageTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"];

        private static AppException NotFound(int id) =>
            new("GALLERY_ITEM_NOT_FOUND", $"Media with ID {id} not found", StatusCodes.Status404NotFound);

        private static AppException Invalid(string code, string message) =>
            new(code, message, StatusCodes.Status400BadRequest);

        private static AppException DirectUploadDisabled() =>
            new("GALLERY_DIRECT_UPLOAD_DISABLED",
                "Direct uploads are not available. Upload images through POST /Gallery/upload.",
                StatusCodes.Status409Conflict);

        private static AppException VideoDisabled() =>
            new("GALLERY_VIDEO_UPLOAD_DISABLED",
                "New gallery videos are not accepted until a video upload policy is approved. Existing videos are unaffected.",
                StatusCodes.Status409Conflict);

        /// <summary>The only key an upload link is ever issued for; never served.</summary>
        public static string StagingKeyFor(MediaUpload upload, MediaOptions options) =>
            $"{options.S3PrivatePrefix}staging/{upload.Id:N}{Path.GetExtension(upload.StorageKey)}";

        public async Task<object> CreateUploadLinkAsync(CreateUploadUrlDto dto)
        {
            if (!directUploads.PreStorageSizeLimitEnforced) throw DirectUploadDisabled();   // AWS-D6, fail closed
            if (storage.Provider != MediaProvider.S3)
                throw new AppException("GALLERY_DIRECT_UPLOAD_UNAVAILABLE",
                    "Direct uploads need the S3 provider. Use POST /Gallery/upload for images.",
                    StatusCodes.Status409Conflict);

            var contentType = (dto.ContentType ?? string.Empty).Trim().ToLowerInvariant();
            if (dto.Category == MediaCategory.GalleryVideo) throw VideoDisabled();
            if (dto.Category != MediaCategory.GalleryImage)
                throw Invalid("INVALID_MEDIA_CATEGORY", "Only GalleryImage can be uploaded to the gallery.");
            if (!ImageTypes.Contains(contentType))
                throw Invalid("UNSUPPORTED_MEDIA_TYPE", "This content type is not accepted for the gallery category.");
            if (dto.Size <= 0) throw Invalid("FILE_EMPTY", "The file is empty.");
            if (dto.Size > media.Options.MaxImageBytes)
                throw new AppException("FILE_TOO_LARGE", "The file is too large.", StatusCodes.Status413PayloadTooLarge);

            media.CountAttempt(currentUser.UserId);
            var upload = media.NewUpload(currentUser.UserId, MediaPurpose.Gallery, contentType, ImageExtension(contentType), dto.Size, verified: false);

            await using var transaction = await db.Database.BeginTransactionAsync();
            await media.LockUserUploadsAsync(currentUser.UserId);
            await media.EnsureActiveOwnerAsync(currentUser.UserId);
            await media.EnsureStoredQuotaAsync(currentUser.UserId);   // issued links count against the quota
            string link;
            try { link = s3.CreateSignedUploadUrl(StagingKeyFor(upload, media.Options), contentType, media.Options.DirectUploadLifetime); }
            catch (MediaStorageException) { throw MediaService.StorageUnavailable(); }
            db.Uploads.Add(upload);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();

            return new
            {
                message = "Pre-Signed Url Created Successfully",
                FileKey = upload.Id.ToString("N"),
                PreSignedUrl = link,
                ExpiresInSeconds = (int)media.Options.DirectUploadLifetime.TotalSeconds,
                Verified = false,
            };
        }

        public async Task<object> UploadImageAsync(byte[] content, string? fileName, string? contentType)
        {
            var result = await media.UploadImageAsync(content, fileName, contentType, MediaPurpose.Gallery, currentUser.UserId);
            return new { fileKey = result.FileKey, contentType = result.ContentType, size = result.SizeBytes };
        }

        public async Task<int> AddToGalleryAsync(CreateGalleryDTO dto)
        {
            if (dto.Category == MediaCategory.GalleryVideo) throw VideoDisabled();
            if (dto.Category != MediaCategory.GalleryImage)
                throw Invalid("INVALID_MEDIA_CATEGORY", "Only GalleryImage can be added to the gallery.");
            if (dto.FileKey is not { Length: 32 } || !MediaService.TryParseFileKey(dto.FileKey, out var id))
                throw MediaService.InvalidReference();

            var upload = await db.Uploads.AsNoTracking().FirstOrDefaultAsync(u =>
                u.Id == id && u.OwnerUserId == currentUser.UserId && u.Purpose == MediaPurpose.Gallery &&
                u.Provider == storage.Provider && (u.AttachedKind == null || u.AttachedKind == MediaAttachKind.Gallery));
            if (upload == null) throw MediaService.InvalidReference();

            if (upload.VerifiedAt == null)
            {
                // A pending direct upload (link issued earlier) is never completed while direct
                // uploads are unavailable: its staging object is not even read (AWS-D6).
                if (!directUploads.PreStorageSizeLimitEnforced) throw DirectUploadDisabled();
                await VerifyDirectUploadAsync(upload);
                upload = await db.Uploads.AsNoTracking().SingleAsync(u => u.Id == id);   // verified size
            }
            if (!upload.ContentType.StartsWith("image/", StringComparison.Ordinal))
                throw Invalid("UNSUPPORTED_MEDIA_TYPE", "The file does not match the gallery category.");

            // Serialized with the deletion of the caller's account (OD-75d, OD-77).
            await using var transaction = await media.BeginOwnerWriteAsync(currentUser.UserId);
            // Ownership, purpose, verification and the Gallery binding, in one conditional update.
            await media.ResolveAsync(dto.FileKey, null, MediaAttachKind.Gallery, currentUser.UserId);

            var item = new Gallery
            {
                FileKey = upload.Id.ToString("N"),
                Title = dto.Title,
                Description = dto.Description,
                Category = dto.Category,
                Type = 'I',
                Size = upload.SizeBytes,
                UploadedByID = currentUser.UserId,
                AddedByUserId = currentUser.UserId,
                RefType = dto.RefType,
                RefID = dto.RefID ?? 0,
                IsPublished = false,                      // published explicitly, never by default
            };
            db.Gallery.Add(item);
            await db.SaveChangesAsync();
            if (transaction != null) await transaction.CommitAsync();
            return item.Id;
        }

        /// <summary>
        /// OD-76. Serialized per account (the same lock as uploads and account deletion), so two
        /// verifications cannot interleave and a deleted account cannot finish one. The staging
        /// object is read once; the bytes checked are the bytes the server writes to the final
        /// key; the row is marked verified only if it is still unverified and still owned.
        /// After that the final key is never written again.
        /// </summary>
        private async Task VerifyDirectUploadAsync(MediaUpload upload)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await media.LockUserUploadsAsync(currentUser.UserId);
            await media.EnsureActiveOwnerAsync(currentUser.UserId);

            var current = await db.Uploads.AsNoTracking().SingleAsync(u => u.Id == upload.Id);
            if (current.VerifiedAt != null) return;                  // verified meanwhile: nothing to write
            if (current.OwnerUserId != currentUser.UserId) throw MediaService.InvalidReference();

            byte[] bytes;
            try
            {
                var staging = StagingKeyFor(current, media.Options);
                var info = await s3.GetObjectInfoAsync(staging);
                if (info == null)
                    throw Invalid("GALLERY_FILE_MISSING", "The file has not been uploaded yet.");
                if (info.Size <= 0)
                    throw Invalid("FILE_EMPTY", "The uploaded file is empty.");
                if (info.Size > media.Options.MaxImageBytes)
                    throw new AppException("FILE_TOO_LARGE", "The uploaded file is too large.", StatusCodes.Status413PayloadTooLarge);
                // One read, bounded by the limit (+1 to notice a larger object).
                bytes = await s3.ReadObjectPrefixAsync(staging, (int)media.Options.MaxImageBytes + 1);
            }
            catch (MediaStorageException) { throw MediaService.StorageUnavailable(); }

            if (bytes.LongLength > media.Options.MaxImageBytes)
                throw new AppException("FILE_TOO_LARGE", "The uploaded file is too large.", StatusCodes.Status413PayloadTooLarge);
            var image = media.Inspect(bytes);
            if (image.ContentType != current.ContentType)
                throw Invalid("UNSUPPORTED_MEDIA_TYPE", "The uploaded file is not the declared image type.");
            bytes = media.Sanitize(bytes, image);                     // OD-79a: the final key holds sanitized bytes only

            try { await storage.SaveAsync(current.StorageKey, bytes, image.ContentType); }
            catch (MediaStorageException) { throw MediaService.StorageUnavailable(); }

            var now = time.GetUtcNow().UtcDateTime;
            var marked = await db.Uploads
                .Where(u => u.Id == current.Id && u.VerifiedAt == null && u.OwnerUserId == currentUser.UserId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.VerifiedAt, now).SetProperty(x => x.SizeBytes, bytes.LongLength));
            if (marked != 1) throw MediaService.InvalidReference();
            await transaction.CommitAsync();
        }

        public async Task<object> GetAsync(int mediaId, bool callerIsAdministrator)
        {
            var item = await db.Gallery.AsNoTracking().FirstOrDefaultAsync(g => g.Id == mediaId);
            if (item == null || item.IsDeleted || item.Category is not (MediaCategory.GalleryImage or MediaCategory.GalleryVideo) ||
                (!callerIsAdministrator && !item.IsPublished))
                throw NotFound(mediaId);

            // A link only for a verified gallery upload bound to the Gallery kind; legacy values
            // and any other upload are never served (OD-66). For a published item this is the
            // only link ever issued to anonymous callers.
            var upload = await EligibleUploadAsync(item);
            var link = upload == null ? null : media.CreateLink(upload);

            return new
            {
                message = "Media Retrieved successfully",
                MediaID = item.Id,
                MediaUrl = link,
                Available = link != null,
                ExpiresInSeconds = link != null ? (int?)media.Options.LinkLifetime.TotalSeconds : null,
                Title = item.Title,
                Type = item.Type,
                Description = item.Description,
                IsPublished = callerIsAdministrator ? item.IsPublished : (bool?)null,
            };
        }

        private async Task<MediaUpload?> EligibleUploadAsync(Gallery item)
        {
            if (item.FileKey is not { Length: 32 } || !MediaService.TryParseFileKey(item.FileKey, out var id)) return null;
            return await db.Uploads.AsNoTracking().FirstOrDefaultAsync(u =>
                u.Id == id && u.Purpose == MediaPurpose.Gallery && u.AttachedKind == MediaAttachKind.Gallery &&
                u.VerifiedAt != null && u.Provider == storage.Provider);
        }

        public async Task<object> UpdateAsync(int mediaId, UpdateGalleryDto dto)
        {
            var changed = await db.Gallery.Where(g => g.Id == mediaId && !g.IsDeleted)
                .ExecuteUpdateAsync(g => g.SetProperty(x => x.Title, dto.Title).SetProperty(x => x.Description, dto.Description));
            if (changed != 1) throw NotFound(mediaId);
            return new { message = "Media updated", MediaID = mediaId };
        }

        public async Task<object> SetPublicationAsync(int mediaId, bool publish)
        {
            var item = await db.Gallery.AsNoTracking().FirstOrDefaultAsync(g => g.Id == mediaId && !g.IsDeleted);
            if (item == null) throw NotFound(mediaId);

            int changed;
            if (publish)
            {
                if (await EligibleUploadAsync(item) == null)
                    throw new AppException("GALLERY_NOT_PUBLISHABLE",
                        "Only items with a verified gallery upload can be published.", StatusCodes.Status409Conflict);
                var now = time.GetUtcNow().UtcDateTime;
                // Conditional: a removal that happened meanwhile wins (and the check constraint backs it).
                changed = await db.Gallery.Where(g => g.Id == mediaId && !g.IsDeleted && g.FileKey == item.FileKey)
                    .ExecuteUpdateAsync(g => g
                        .SetProperty(x => x.IsPublished, true)
                        .SetProperty(x => x.PublishedAt, now)
                        .SetProperty(x => x.PublishedByUserId, (int?)currentUser.UserId));
            }
            else
            {
                // Unpublishing keeps the last publication audit (history).
                changed = await db.Gallery.Where(g => g.Id == mediaId && !g.IsDeleted)
                    .ExecuteUpdateAsync(g => g.SetProperty(x => x.IsPublished, false));
            }
            if (changed != 1) throw NotFound(mediaId);
            return new { message = publish ? "Media published" : "Media unpublished", MediaID = mediaId, IsPublished = publish };
        }

        public async Task<int> DeleteAsync(int mediaId)
        {
            // Hidden and unpublished in one statement; the record, its id and the file are kept.
            var changed = await db.Gallery.Where(g => g.Id == mediaId && !g.IsDeleted)
                .ExecuteUpdateAsync(g => g.SetProperty(x => x.IsDeleted, true).SetProperty(x => x.IsPublished, false));
            if (changed != 1) throw NotFound(mediaId);
            return mediaId;
        }

        private static string ImageExtension(string contentType) => contentType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            _ => ".gif",
        };
    }
}
