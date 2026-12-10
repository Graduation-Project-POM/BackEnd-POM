namespace MIO.Core.DTOs
{
    public class AuthResponseDTO
    {
        public required string AccessToken { get; set; }
        public required string RefreshToken { get; set; }
        public DateTime ExpiresAt { get; set; }
        public int UserId { get; set; }
        public string? UserName { get; set; }
        public string? Role { get; set; }

        public int? TrainerId { get; set; }

        public bool MustChangePassword { get; set; }
    }
}
