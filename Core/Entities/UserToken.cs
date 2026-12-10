namespace MIO.Core.Entities;

public class UserToken
{
    public int Id { get; set; }

    public int UserId { get; set; }
    public User User { get; set; } = null!;

    public string Purpose { get; set; } = string.Empty;

    public string TokenHash { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }

    public DateTime? UsedAt { get; set; }

    public DateTime? RevokedAt { get; set; }
}

public static class UserTokenPurpose
{
    public const string EmailVerification = "EmailVerification";
    public const string AccountActivation = "AccountActivation";
    public const string PasswordReset = "PasswordReset";

    public const string EmailChange = "EmailChange";

    public static readonly string[] All = [EmailVerification, AccountActivation, PasswordReset, EmailChange];
}
