using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MIO.API.Media;
using MIO.Core.Entities;
using MIO.Core.Interfaces;
using MIO.Infrastructure;
using MIO.Infrastructure.Media;

namespace MIO2.API.Controllers;

/// <summary>
/// Phase 5 media endpoints. There is deliberately no endpoint that signs an arbitrary key:
/// delivery links are only produced inside responses the caller was already allowed to
/// receive (MediaLinkResultFilter).
/// </summary>
[ApiController]
public class MediaController(
    MediaService media,
    MediaReportService reports,
    ICurrentUserService currentUser,
    AppDbContext db,
    IMediaStorage storage,
    MediaLinkSigner signer,
    TimeProvider time) : ControllerBase
{
    /// <summary>
    /// Uploads an image. purpose=content (problem statements, solutions, comments; default) or
    /// purpose=profile (the caller's own profile image). Answer: fileKey (store this in the
    /// record) and a short-lived preview url (never store it).
    /// </summary>
    [HttpPost("api/Media/images")]
    [Authorize]
    // No action parameters on purpose: model binding would read the multipart body before
    // UploadReader can apply the size limits.
    public Task<ActionResult> UploadImage() =>
        UploadAsync(Request.Query["purpose"].ToString().Trim().ToLowerInvariant() switch
        {
            "" or "content" => MediaPurpose.Content,
            "profile" => MediaPurpose.ProfileImage,
            _ => throw new MIO.Core.Settings.AppException("INVALID_MEDIA_PURPOSE", "Unknown upload purpose.", StatusCodes.Status400BadRequest),
        });

    [NonAction]
    public async Task<ActionResult> UploadAsync(string purpose)
    {
        UploadReader.RejectDeclaredOversize(Request, media.Options.MaxImageBytes);
        await media.BeginUploadAsync(currentUser.UserId);
        var file = await UploadReader.ReadSingleFileAsync(Request, media.Options.MaxImageBytes);
        var result = await media.UploadImageAsync(file.Content, file.FileName, file.ContentType, purpose, currentUser.UserId);
        Response.Headers.CacheControl = "no-store, private";
        return Ok(new
        {
            fileKey = result.FileKey,
            url = result.Url,
            contentType = result.ContentType,
            size = result.SizeBytes,
            expiresInSeconds = (int)media.Options.LinkLifetime.TotalSeconds,
        });
    }

    /// <summary>
    /// Local provider delivery. Anonymous on purpose (an &lt;img&gt; tag cannot send a bearer
    /// token): the signature proves that the application authorised this file for a caller
    /// within the last few minutes. Any failure answers 404 without saying why.
    /// </summary>
    [HttpGet("media/{id}")]
    [AllowAnonymous]
    public async Task<IActionResult> Deliver(string id, [FromQuery] long? exp, [FromQuery] string? sig)
    {
        if (storage is not LocalMediaStorage local) return NotFound();
        if (id.Length != 32 || !MediaService.TryParseFileKey(id, out var uploadId) || exp is not long expires) return NotFound();

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var remaining = expires - now;
        // Expired, or further ahead than any link this server issues.
        if (remaining <= 0 || remaining > (long)media.Options.LinkLifetime.TotalSeconds + 60) return NotFound();

        var upload = await db.Uploads.AsNoTracking().FirstOrDefaultAsync(u => u.Id == uploadId);
        if (upload is not { Provider: MediaProvider.Local, VerifiedAt: not null }) return NotFound();
        if (!signer.Verify(upload.Id, upload.Purpose, expires, sig)) return NotFound();

        string path;
        try { path = local.PathFor(upload.StorageKey); }
        catch (MIO2.Core.Interfaces.MediaStorageException) { return NotFound(); }
        if (!System.IO.File.Exists(path)) return NotFound();

        Response.Headers.CacheControl = $"private, max-age={Math.Min(remaining, (long)media.Options.LinkLifetime.TotalSeconds)}";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentDisposition = "inline";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return PhysicalFile(path, upload.ContentType, enableRangeProcessing: false);
    }

    /// <summary>OD-66: stored references that are not registered uploads (ids and counts only).</summary>
    [HttpGet("api/Media/reports/legacy")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> LegacyReport() => Ok(await reports.LegacyReportAsync());

    /// <summary>OD-69: orphan report. Report only — nothing is cleaned up.</summary>
    [HttpGet("api/Media/reports/orphans")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> OrphanReport([FromQuery] bool checkStorage = false) =>
        Ok(await reports.OrphanReportAsync(checkStorage));
}
