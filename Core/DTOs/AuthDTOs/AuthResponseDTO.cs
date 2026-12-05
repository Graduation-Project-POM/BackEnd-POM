namespace MIO.Core.DTOs
{
    public class AuthResponseDTO
    {
        public string AccessToken { get; set; }
        public string RefreshToken { get; set; }
        public DateTime ExpiresAt { get; set; }
        public int UserId { get; set; }
        public string UserName { get; set; }
        public string Role { get; set; }

        public int? TrainerId { get; set; }

        // True when an administrator chose this account's password: the user has to
        // change it (PUT /User/me/password) before any other endpoint answers.
        public bool MustChangePassword { get; set; }
    }
}
