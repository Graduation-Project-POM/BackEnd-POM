using System.Globalization;
using Microsoft.Extensions.Configuration;
using MIO.Core.Entities;

namespace MIO.Infrastructure.Media;

/// <summary>
/// Media configuration (section "Media"). Every value has an approved or documented default
/// and is validated at start-up (see Validate); an invalid value stops the application.
/// </summary>
public sealed class MediaOptions
{
    /// <summary>"Local" (default) or "S3". Never switched automatically: there is no fallback.</summary>
    public string Provider { get; init; } = MediaProvider.Local;

    /// <summary>Private root for the Local provider; outside wwwroot. Relative paths are taken from the content root.</summary>
    public string LocalRoot { get; init; } = Path.Combine("App_Data", "private-media");

    /// <summary>Prefix for private objects in the bucket (OD-70). Must not be a public media prefix.</summary>
    public string S3PrivatePrefix { get; init; } = "private/media/";

    /// <summary>
    /// OD-70: the S3 provider stays disabled until the owner has verified that the private
    /// prefix is not publicly readable (AWS_PRIVATE_PREFIX_OWNER_CHECKLIST.md) and sets this to true.
    /// </summary>
    public bool S3PrivatePrefixVerified { get; init; }

    /// <summary>OD-71: lifetime of a delivery link, minutes (default 5; 1–60).</summary>
    public int SignedLinkMinutes { get; init; } = 5;

    /// <summary>OD-76: lifetime of a direct (S3) gallery upload link; 10 minutes, configurable.</summary>
    public int DirectUploadMinutes { get; init; } = 10;

    /// <summary>OD-68: maximum image size in bytes (default 5 MB).</summary>
    public long MaxImageBytes { get; init; } = 5 * 1024 * 1024;

    /// <summary>OD-68: uploads per user per hour / per day (defaults 30 / 200).</summary>
    public int UploadsPerHour { get; init; } = 30;
    public int UploadsPerDay { get; init; } = 200;

    /// <summary>Existing gallery video limit (200 MB), kept as it was.</summary>
    public long MaxVideoBytes { get; init; } = 200L * 1024 * 1024;

    // Resource limits for image structure (decompression-bomb protection). The server never
    // decodes pixels; these bound what browsers are asked to decode. OD-73 / OD-73a (approved):
    // 4096 x 4096, 16,000,000 pixels per image or frame, 100 frames, 32,000,000 decoded pixels
    // in total over all frames.
    public int MaxImageWidth { get; init; } = 4096;
    public int MaxImageHeight { get; init; } = 4096;
    public long MaxImagePixels { get; init; } = 16_000_000;
    public int MaxAnimationFrames { get; init; } = 100;
    public long MaxAnimationTotalPixels { get; init; } = 32_000_000;

    /// <summary>Optional dedicated key for local delivery links; derived from the JWT key when absent.</summary>
    public string? SigningKey { get; init; }

    public TimeSpan LinkLifetime => TimeSpan.FromMinutes(SignedLinkMinutes);
    public TimeSpan DirectUploadLifetime => TimeSpan.FromMinutes(DirectUploadMinutes);

    public static MediaOptions From(IConfiguration configuration)
    {
        var s = configuration.GetSection("Media");
        return new MediaOptions
        {
            Provider = s["Provider"] is { Length: > 0 } p ? p : MediaProvider.Local,
            LocalRoot = s["LocalRoot"] is { Length: > 0 } r ? r : Path.Combine("App_Data", "private-media"),
            S3PrivatePrefix = s["S3PrivatePrefix"] is { Length: > 0 } x ? x : "private/media/",
            S3PrivatePrefixVerified = bool.TryParse(s["S3PrivatePrefixVerified"], out var v) && v,
            SignedLinkMinutes = Int(s, "SignedLinkMinutes", 5),
            DirectUploadMinutes = Int(s, "DirectUploadMinutes", 10),
            MaxImageBytes = Long(s, "MaxImageBytes", 5 * 1024 * 1024),
            UploadsPerHour = Int(s, "UploadsPerHour", 30),
            UploadsPerDay = Int(s, "UploadsPerDay", 200),
            MaxVideoBytes = Long(s, "MaxVideoBytes", 200L * 1024 * 1024),
            MaxImageWidth = Int(s, "MaxImageWidth", 4096),
            MaxImageHeight = Int(s, "MaxImageHeight", 4096),
            MaxImagePixels = Long(s, "MaxImagePixels", 16_000_000),
            MaxAnimationFrames = Int(s, "MaxAnimationFrames", 100),
            MaxAnimationTotalPixels = Long(s, "MaxAnimationTotalPixels", 32_000_000),
            SigningKey = s["SigningKey"] is { Length: > 0 } k ? k : null,
        };
    }

    // An unparsable value becomes -1, which Validate reports.
    private static int Int(IConfigurationSection s, string key, int fallback) =>
        s[key] is not { Length: > 0 } t ? fallback : int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1;

    private static long Long(IConfigurationSection s, string key, long fallback) =>
        s[key] is not { Length: > 0 } t ? fallback : long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1;

    /// <summary>Problems with this configuration; empty when it is usable.</summary>
    public IReadOnlyList<string> Validate(bool s3Configured)
    {
        var errors = new List<string>();
        if (Provider is not (MediaProvider.Local or MediaProvider.S3))
            errors.Add("Media:Provider must be 'Local' or 'S3'.");
        if (Provider == MediaProvider.S3)
        {
            if (!S3PrivatePrefixVerified)
                errors.Add("Media:Provider is 'S3' but Media:S3PrivatePrefixVerified is not true. Private S3 storage stays disabled until the bucket policy has been verified (AWS_PRIVATE_PREFIX_OWNER_CHECKLIST.md).");
            if (!s3Configured)
                errors.Add("Media:Provider is 'S3' but the AWS settings are missing or placeholders.");
        }
        if (string.IsNullOrWhiteSpace(S3PrivatePrefix) || !S3PrivatePrefix.EndsWith('/') || S3PrivatePrefix.StartsWith('/') ||
            S3PrivatePrefix.Contains("..") || S3PrivatePrefix.StartsWith("imoImgs", StringComparison.OrdinalIgnoreCase) ||
            S3PrivatePrefix.StartsWith("uploads/", StringComparison.OrdinalIgnoreCase))
            errors.Add("Media:S3PrivatePrefix must be a relative prefix ending in '/', separate from public media prefixes.");
        if (SignedLinkMinutes is < 1 or > 60)
            errors.Add("Media:SignedLinkMinutes must be between 1 and 60.");
        if (DirectUploadMinutes is < 1 or > 60)
            errors.Add("Media:DirectUploadMinutes must be between 1 and 60.");
        if (MaxImageBytes is < 1024 or > 50L * 1024 * 1024)
            errors.Add("Media:MaxImageBytes must be between 1 KB and 50 MB.");
        if (MaxVideoBytes is < 1024 or > 2L * 1024 * 1024 * 1024)
            errors.Add("Media:MaxVideoBytes must be between 1 KB and 2 GB.");
        if (UploadsPerHour < 1 || UploadsPerDay < 1 || UploadsPerHour > UploadsPerDay)
            errors.Add("Media:UploadsPerHour and Media:UploadsPerDay must be positive, and the hourly value cannot exceed the daily one.");
        if (MaxImageWidth is < 1 or > 65_535 || MaxImageHeight is < 1 or > 65_535)
            errors.Add("Media:MaxImageWidth and Media:MaxImageHeight must be between 1 and 65535.");
        if (MaxImagePixels is < 1 or > 1_000_000_000)
            errors.Add("Media:MaxImagePixels must be between 1 and 1,000,000,000.");
        if (MaxAnimationFrames is < 1 or > 10_000)
            errors.Add("Media:MaxAnimationFrames must be between 1 and 10000.");
        if (MaxAnimationTotalPixels < MaxImagePixels || MaxAnimationTotalPixels > 10_000_000_000)
            errors.Add("Media:MaxAnimationTotalPixels must be at least Media:MaxImagePixels and at most 10,000,000,000.");
        if (SigningKey is { } key && System.Text.Encoding.UTF8.GetByteCount(key) < 32)
            errors.Add("Media:SigningKey must be at least 32 bytes when it is set.");
        return errors;
    }
}
