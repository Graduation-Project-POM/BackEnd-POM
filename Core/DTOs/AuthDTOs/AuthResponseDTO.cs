namespace MIO.Core.DTOs
{
    public class AuthResponseDTO
    {
        public required string AccessToken { get; set; }
        public required string RefreshToken { get; set; }
        public DateTime ExpiresAt { get; set; }
        public int UserId { get; set; }
        public string? UserName { get; set; }   // not set on refresh/legacy-upgrade responses
        public string? Role { get; set; }   // not set on refresh/legacy-upgrade responses

        public int? TrainerId { get; set; }

        // True when an administrator chose this account's password: the user has to
        // change it (PUT /User/me/password) before any other endpoint answers.
        public bool MustChangePassword { get; set; }
    }
}
