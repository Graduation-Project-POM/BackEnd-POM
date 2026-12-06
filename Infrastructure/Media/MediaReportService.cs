using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;

namespace MIO.Infrastructure.Media;

/// <summary>
/// Read-only reports for administrators (OD-66, OD-69). Nothing is deleted, moved, changed
/// or served by them. They return identifiers and counts only: no file contents, no stored
/// reference values (legacy values may be URLs or paths) and no delivery links.
/// </summary>
public sealed class MediaReportService(AppDbContext db, IMediaStorage storage, TimeProvider time, MediaOptions options,
    MIO2.Core.Interfaces.IS3Service s3)
{
    /// <summary>One stored image reference of a record.</summary>
    private sealed record Reference(string Table, string Column, int RecordId, string Value, bool Historical);

    private async Task<List<Reference>> LoadReferencesAsync()
    {
        var refs = new List<Reference>();
        refs.AddRange((await db.Problems.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.PhotoFileKey != null && p.PhotoFileKey != "")
                .Select(p => new { Id = p.ID, p.PhotoFileKey, p.IsDeleted }).ToListAsync())
            .Select(p => new Reference("Problems", "PhotoFileKey", p.Id, p.PhotoFileKey!, p.IsDeleted)));
        // Contest submissions are kept as evaluation history.
        refs.AddRange((await db.ProblemStudents.AsNoTracking()
                .Where(s => s.SubmittedSolutionPhotoKey != null && s.SubmittedSolutionPhotoKey != "")
                .Select(s => new { s.Id, s.SubmittedSolutionPhotoKey }).ToListAsync())
            .Select(s => new Reference("ProblemStudents", "SubmittedSolutionPhotoKey", s.Id, s.SubmittedSolutionPhotoKey!, true)));
        refs.AddRange((await db.ProblemBankSubmissions.AsNoTracking()
                .Where(s => s.SolutionPhotoKey != null && s.SolutionPhotoKey != "")
                .Select(s => new { s.Id, s.SolutionPhotoKey }).ToListAsync())
            .Select(s => new Reference("ProblemBankSubmissions", "SolutionPhotoKey", s.Id, s.SolutionPhotoKey!, false)));
        refs.AddRange((await db.ProblemComments.IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.PhotoFileKey != null && c.PhotoFileKey != "")
                .Select(c => new { c.Id, c.PhotoFileKey }).ToListAsync())
            .Select(c => new Reference("ProblemComments", "PhotoFileKey", c.Id, c.PhotoFileKey!, false)));
        refs.AddRange((await db.Users.IgnoreQueryFilters().AsNoTracking()
                .Where(u => u.ProfileImageUrl != null && u.ProfileImageUrl != "")
                .Select(u => new { u.Id, u.ProfileImageUrl }).ToListAsync())
            .Select(u => new Reference("Users", "ProfileImageUrl", u.Id, u.ProfileImageUrl, false)));
        refs.AddRange((await db.Gallery.IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.FileKey != null && g.FileKey != "")
                .Select(g => new { g.Id, g.FileKey, g.IsDeleted }).ToListAsync())
            .Select(g => new Reference("Gallery", "FileKey", g.Id, g.FileKey, g.IsDeleted)));
        return refs;
    }

    private static string Classify(string value)
    {
        var v = value.Trim();
        if (v.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || v.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "ExternalOrStorageUrl";
        if (v.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) || v.StartsWith("uploads/", StringComparison.OrdinalIgnoreCase))
            return "LocalPublicUploadPath";
        if (v.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return "InlineData";
        if (MediaService.TryParseFileKey(v, out _)) return "UnknownFileKey";
        return "Other";
    }

    /// <summary>OD-66: references that are not registered uploads. They are kept, never served.</summary>
    public async Task<object> LegacyReportAsync()
    {
        var refs = await LoadReferencesAsync();
        var known = await KnownIdsAsync(refs);
        var legacy = refs.Where(r => !IsRegistered(r.Value, known)).ToList();
        return new
        {
            generatedAt = time.GetUtcNow().UtcDateTime,
            note = "Legacy references are preserved and not served. Ownership is not inferred. Values are not shown; review records by id.",
            total = legacy.Count,
            byColumn = legacy.GroupBy(r => $"{r.Table}.{r.Column}")
                .Select(g => new
                {
                    column = g.Key,
                    count = g.Count(),
                    byKind = g.GroupBy(r => Classify(r.Value)).Select(k => new { kind = k.Key, count = k.Count() }),
                    recordIds = g.Select(r => r.RecordId).OrderBy(i => i).Take(500),
                })
                .OrderBy(x => x.column),
        };
    }

    /// <summary>OD-69: report only. Nothing is cleaned up.</summary>
    public async Task<object> OrphanReportAsync(bool checkStorage)
    {
        var refs = await LoadReferencesAsync();
        var known = await KnownIdsAsync(refs);
        var uploads = await db.Uploads.AsNoTracking().ToListAsync();

        var referencedBy = refs
            .Where(r => r.Value.Length == 32 && MediaService.TryParseFileKey(r.Value, out _))
            .GroupBy(r => r.Value.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.ToList());

        var unreferenced = new List<Guid>();
        var detached = new List<Guid>();
        var historicalOnly = new List<Guid>();
        var ownerMissing = new List<Guid>();
        var unconfirmed = new List<Guid>();
        foreach (var u in uploads)
        {
            var key = u.Id.ToString("N");
            referencedBy.TryGetValue(key, out var using_);
            if (u.VerifiedAt == null) unconfirmed.Add(u.Id);
            else if (using_ == null || using_.Count == 0)
            {
                if (u.AttachedKind == null) unreferenced.Add(u.Id);
                else detached.Add(u.Id);
            }
            else if (using_.All(r => r.Historical)) historicalOnly.Add(u.Id);
            if (u.OwnerUserId == null) ownerMissing.Add(u.Id);       // owner account deleted (OD-75)
        }

        var legacy = refs.Where(r => !IsRegistered(r.Value, known)).ToList();

        object missing;
        if (checkStorage)
        {
            var missingIds = new List<Guid>();
            var notChecked = 0;
            foreach (var u in uploads.Where(u => u.VerifiedAt != null))
            {
                if (u.Provider != storage.Provider) { notChecked++; continue; }
                bool? exists;
                try { exists = await storage.ExistsAsync(u.StorageKey); }
                catch (MIO2.Core.Interfaces.MediaStorageException) { exists = null; }
                if (exists == false) missingIds.Add(u.Id);
                else if (exists == null) notChecked++;
            }
            missing = new { checkedProvider = storage.Provider, count = missingIds.Count, uploadIds = missingIds.Take(500), notChecked };
        }
        else missing = new { checkedProvider = (string?)null, note = "Pass checkStorage=true to check the active provider." };

        // AWS-D7 (reporting only). Direct uploads are recognisable from the metadata alone: an
        // upload through the application is created verified (VerifiedAt == CreatedAt); a direct
        // upload starts unverified and, if verified, later. Each direct upload had one staging
        // object key (derived from its id); each verified upload has one finalized object key.
        var now = time.GetUtcNow().UtcDateTime;
        var direct = uploads.Where(u => u.Provider == MediaProvider.S3 && u.Purpose == MediaPurpose.Gallery &&
                                        (u.VerifiedAt == null || u.VerifiedAt != u.CreatedAt)).ToList();
        var pending = uploads.Where(u => u.VerifiedAt == null && u.CreatedAt + options.DirectUploadLifetime > now).Select(u => u.Id).ToList();
        var expired = uploads.Where(u => u.VerifiedAt == null && u.CreatedAt + options.DirectUploadLifetime <= now).Select(u => u.Id).ToList();
        object stagingCheck;
        if (checkStorage && storage.Provider == MediaProvider.S3)
        {
            int present = 0, absent = 0, unchecked_ = 0;
            foreach (var u in direct)
            {
                try
                {
                    if (await s3.GetObjectInfoAsync(MIO2.Infrastructure.Services.GalleryServices.StagingKeyFor(u, options)) != null) present++;
                    else absent++;
                }
                catch (MIO2.Core.Interfaces.MediaStorageException) { unchecked_++; }
            }
            stagingCheck = new { checkedProvider = MediaProvider.S3, present, absent, notChecked = unchecked_ };
        }
        else stagingCheck = new { checkedProvider = (string?)null, note = "Staging objects exist only with the S3 provider; pass checkStorage=true there to check them." };

        return new
        {
            generatedAt = time.GetUtcNow().UtcDateTime,
            note = "Report only (OD-69). No file or record is deleted, moved or changed. Retention decisions are manual.",
            uploads = uploads.Count,
            unreferenced = new { description = "Confirmed uploads never attached to any record.", count = unreferenced.Count, uploadIds = unreferenced.Take(500) },
            previouslyReferencedDetached = new { description = "Uploads that were attached once and are no longer referenced.", count = detached.Count, uploadIds = detached.Take(500) },
            unconfirmedGalleryUploads = new { description = "Gallery upload links issued but never confirmed.", count = unconfirmed.Count, uploadIds = unconfirmed.Take(500) },
            pendingDirectUploads = new { description = "Unverified uploads whose upload link has not expired yet.", count = pending.Count, uploadIds = pending.Take(500) },
            expiredUnverifiedUploads = new { description = "Unverified uploads whose upload link has expired; never served or attached; kept (AWS-D7).", count = expired.Count, uploadIds = expired.Take(500) },
            storageObjects = new
            {
                description = "Objects the application expects from its own metadata. This is not an inventory of the bucket.",
                finalizedExpected = uploads.Count(u => u.VerifiedAt != null),
                stagingExpected = direct.Count,
                staging = stagingCheck,
                limitations = "Objects written outside the application (legacy public prefixes, manual uploads, partial or failed writes, object versions) are not visible here. A complete inventory needs a bucket listing or S3 Inventory, which the application is deliberately not granted. Staging objects are retained indefinitely and count towards storage costs (AWS-D7).",
            },
            unverifiedLegacyReferences = new { description = "Stored references that are not registered uploads (see the legacy report).", count = legacy.Count },
            missingStorageObjects = missing,
            requiredByHistoricalRecordsOnly = new { description = "Referenced only by contest submissions, deleted problems or deleted gallery items: keep.", count = historicalOnly.Count, uploadIds = historicalOnly.Take(500) },
            uncertainOwnership = new
            {
                description = "Legacy references (no owner recorded) and uploads whose owner account was deleted (ownership cleared; the original uploader is kept for audit only).",
                legacyReferences = legacy.Count,
                uploadsWithoutOwnerAccount = ownerMissing.Count,
                uploadIds = ownerMissing.Take(500),
            },
        };
    }

    private async Task<HashSet<string>> KnownIdsAsync(List<Reference> refs)
    {
        var ids = refs.Select(r => r.Value.Trim())
            .Where(v => v.Length == 32 && MediaService.TryParseFileKey(v, out _))
            .Select(v => Guid.ParseExact(v, "N"))
            .Distinct()
            .ToList();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in ids.Chunk(1000))
            foreach (var id in await db.Uploads.AsNoTracking().Where(u => chunk.Contains(u.Id)).Select(u => u.Id).ToListAsync())
                found.Add(id.ToString("N"));
        return found;
    }

    private static bool IsRegistered(string value, HashSet<string> known) => known.Contains(value.Trim());
}
