using MIO.Core.DTOs.StudentDTO;
using MIO.Core.DTOs.StudentDtos;
using MIO.Core.DTOs.TrainerDtos;
using MIO.Core.Entities;
using MIO.Core.Enums;

namespace MIO.Core.DTOs.UserDtos
{
    public class UserResponseDTO
    {
        public int Id { get; set; }
        public required string FirstName { get; set; }
        public string? MiddleName { get; set; }
        public required string LastName { get; set; }
        public required string Email { get; set; }
        public required string UserName { get; set; }
        public string? PhoneNumber { get; set; }
        /// <summary>
        /// The account's current role (1 Admin, 2 Trainer, 3 Student), sent as a number. The admin
        /// Users page shows it; a trainer or student profile alone does not tell the role, because a
        /// profile from an earlier role is kept when the role changes.
        /// </summary>
        public Role RoleID { get; set; }
        public Gender? Gender { get; set; }
        [MIO.Core.Settings.MediaReference("Profile", EmptyStringWhenMissing = true)] public required string ProfileImageUrl { get; set; }
        public string? Bio { get; set; }
        public bool IsActive { get; set; }
        public bool EmailVerified { get; set; }
        public bool EmailVerificationExempt { get; set; }
        public bool MustChangePassword { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime LastUpdatedAt { get; set; }


       public BasicTrainerDTO? BasicTrainer { get; set; }
        public BasicStudentDTO? BasicStudent { get; set; } 

    }
}
