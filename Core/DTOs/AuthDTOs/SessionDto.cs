namespace MIO.Core.DTOs;

public class SessionDto
{
    public Guid Id { get; set; }
    public string? DeviceLabel { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool IsCurrent { get; set; }
}
