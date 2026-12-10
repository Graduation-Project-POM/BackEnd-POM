namespace MIO.Core.Entities;

public class UserSession
{
    public Guid Id { get; set; }

    public int UserId { get; set; }
    public User User { get; set; } = null!;

    public string RefreshTokenHash { get; set; } = string.Empty;

    public int Generation { get; set; } = 1;

    public DateTime CreatedAt { get; set; }

    public DateTime LastUsedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    public string? RevokedReason { get; set; }

    public string? DeviceLabel { get; set; }
}

public static class SessionRevocationReason
{
    public const string Logout = "Logout";
    public const string LogoutAll = "LogoutAll";
    public const string RevokedByUser = "RevokedByUser";
    public const string ReuseDetected = "ReuseDetected";
    public const string PasswordChanged = "PasswordChanged";
    public const string RoleChanged = "RoleChanged";
    public const string EmailChanged = "EmailChanged";
    public const string Deactivated = "Deactivated";
}
