using MIO.Core.Enums;

namespace MIO.Core.Entities
{
    public class User
    {
        public int Id { get; set; }
        public required string FirstName { get; set; }
        public string? MiddleName { get; set; }
        public required string LastName { get; set; }
        public string Email { get; set; }
        public string UserName { get; set; }
        public  byte[] PasswordHash { get; set; }
        public  byte[] PasswordSalt { get; set; }
        public string? PhoneNumber { get; set; }
        public Gender? Gender { get; set; }
        public string ProfileImageUrl { get; set; }
        public string? Bio { get; set; }
        public bool IsActive { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime LastUpdatedAt { get; set; }
        public Role RoleID { get; set; } = Role.Student;



        public Trainer Trainer { get; set; }
        public Student Student { get; set; }
        
        // ── E-mail ownership and password state ─────────────────────────────
        // Three different things, never mixed up:
        //  - EmailVerifiedAt set:            the owner proved the address through a link we sent.
        //  - EmailVerificationExempt = true: an account that existed before verification was
        //                                    introduced (or the bootstrap administrator). It may
        //                                    be used, but nothing was ever proven.
        //  - neither:                        awaiting verification; the account cannot be used.
        public DateTime? EmailVerifiedAt { get; set; }
        public bool EmailVerificationExempt { get; set; }

        // True after an administrator chose the password. The user has to replace it before
        // doing anything else.
        public bool MustChangePassword { get; set; }

        //Refresh Token
        public string? RefreshTokenHash { get; set; }
        public DateTime? RefreshTokenExpiresAt { get; set; }
        public DateTime? RefreshTokenRevokedAt { get; set; }
        

    }
}
