namespace MIO.Core.DTOs;

/// <summary>One of the caller's own sign-ins. Contains no token and no address.</summary>
public class SessionDto
{
    public Guid Id { get; set; }
    public string? DeviceLabel { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    /// <summary>True for the session this request was made with.</summary>
    public bool IsCurrent { get; set; }
}
