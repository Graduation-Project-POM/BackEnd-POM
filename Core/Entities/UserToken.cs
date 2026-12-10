namespace MIO.Core.Entities;

/// <summary>
/// A single-use link token for one account and one purpose (verify an e-mail address,
/// activate an account and set its first password, reset a forgotten password).
///
/// Only a SHA-256 hash of the token is stored; the token itself exists only in the link
/// that is e-mailed. A token is valid while it is neither used, nor revoked, nor expired.
/// </summary>
public class UserToken
{
    public int Id { get; set; }

    public int UserId { get; set; }
    public User User { get; set; } = null!;

    /// <summary>One of <see cref="UserTokenPurpose"/>. A token never works for another purpose.</summary>
    public string Purpose { get; set; } = string.Empty;

    /// <summary>SHA-256 of the token. Never the token itself.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// The e-mail address the link was sent to. A verification or activation token proves
    /// this address only; if the account's address has changed since, the token is useless.
    /// </summary>
    public string Email { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }

    /// <summary>Set once, in one conditional statement, when the token is consumed.</summary>
    public DateTime? UsedAt { get; set; }

    /// <summary>Set when a newer token replaces this one or it is cancelled.</summary>
    public DateTime? RevokedAt { get; set; }
}

public static class UserTokenPurpose
{
    public const string EmailVerification = "EmailVerification";
    public const string AccountActivation = "AccountActivation";
    public const string PasswordReset = "PasswordReset";

    /// <summary>
    /// Confirms a requested change of the account's e-mail address. The token's Email is the
    /// NEW address; the account keeps its current address until this token is used.
    /// </summary>
    public const string EmailChange = "EmailChange";

    public static readonly string[] All = [EmailVerification, AccountActivation, PasswordReset, EmailChange];
}
