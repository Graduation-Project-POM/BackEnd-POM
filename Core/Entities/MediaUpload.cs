namespace MIO.Core.Entities;

public class MediaUpload
{
    public Guid Id { get; init; }

    public int? OwnerUserId { get; init; }

    public int UploadedByUserId { get; init; }

    public string Provider { get; init; } = string.Empty;

    public string StorageKey { get; init; } = string.Empty;

    public string Purpose { get; init; } = string.Empty;

    public string ContentType { get; init; } = string.Empty;

    public long SizeBytes { get; init; }

    public DateTime CreatedAt { get; init; }

    public DateTime? VerifiedAt { get; init; }

    public string? AttachedKind { get; init; }

    public DateTime? FirstAttachedAt { get; init; }
}

public static class MediaProvider
{
    public const string Local = "Local";
    public const string S3 = "S3";
}

public static class MediaPurpose
{
    public const string Content = "Content";
    public const string ProfileImage = "ProfileImage";
    public const string Gallery = "Gallery";
}

public static class MediaAttachKind
{
    public const string Problem = "Problem";
    public const string ContestSolution = "ContestSolution";
    public const string BankSolution = "BankSolution";
    public const string Comment = "Comment";
    public const string Profile = "Profile";
    public const string Gallery = "Gallery";

    public static string RequiredPurpose(string kind) => kind switch
    {
        Profile => MediaPurpose.ProfileImage,
        Gallery => MediaPurpose.Gallery,
        _ => MediaPurpose.Content,
    };
}
