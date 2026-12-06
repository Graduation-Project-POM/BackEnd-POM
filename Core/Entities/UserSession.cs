namespace MIO.Core.Entities;

/// <summary>
/// One sign-in on one device or browser. Each session has its own refresh token, so
/// signing in elsewhere, signing out here, or a problem with this session never affects
/// the user's other sessions.
///
/// Only a hash of the current refresh token is stored. The token itself carries the
/// session id and a generation number, protected by a keyed signature, so the server can
/// recognise a token it issued earlier for this session (see RefreshTokens).
/// No IP address and no browser fingerprint are stored.
/// </summary>
public class UserSession
{
    public Guid Id { get; set; }

    public int UserId { get; set; }
    public User User { get; set; } = null!;

    /// <summary>SHA-256 of the current refresh token. Never the token itself.</summary>
    public string RefreshTokenHash { get; set; } = string.Empty;

    /// <summary>Number of the current refresh token; raised by one on every rotation.</summary>
    public int Generation { get; set; } = 1;

    public DateTime CreatedAt { get; set; }

    /// <summary>Last successful sign-in or token renewal. Not changed by rejected requests.</summary>
    public DateTime LastUsedAt { get; set; }

    /// <summary>Sliding: moved forward on every successful renewal, never by anything else.</summary>
    public DateTime ExpiresAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    /// <summary>Why the session ended (see SessionRevocationReason). Never contains a token.</summary>
    public string? RevokedReason { get; set; }

    /// <summary>Coarse, human-readable label such as "Chrome on Windows". Not the raw user agent.</summary>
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
