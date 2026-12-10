using MIO.Core.Enums;

namespace MIO.Core.Entities
{
    public class User
    {
        public int Id { get; set; }
        public required string FirstName { get; set; }
        public string? MiddleName { get; set; }
        public required string LastName { get; set; }
        public required string Email { get; set; }
        public required string UserName { get; set; }
        public required byte[] PasswordHash { get; set; }
        public required byte[] PasswordSalt { get; set; }
        public string? PhoneNumber { get; set; }
        public Gender? Gender { get; set; }
        public required string ProfileImageUrl { get; set; }
        public string? Bio { get; set; }
        public bool IsActive { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime LastUpdatedAt { get; set; }
        public Role RoleID { get; set; } = Role.Student;



        public Trainer? Trainer { get; set; }
        public Student? Student { get; set; }
        public DateTime? EmailVerifiedAt { get; set; }
        public bool EmailVerificationExempt { get; set; }

        public bool MustChangePassword { get; set; }

        public string? RefreshTokenHash { get; set; }
        public DateTime? RefreshTokenExpiresAt { get; set; }
        public DateTime? RefreshTokenRevokedAt { get; set; }
        

    }
}
