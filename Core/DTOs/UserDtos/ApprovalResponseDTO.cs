namespace MIO.Core.DTOs.UserDtos
{
    // One sign-up request on the admin Approvals page, whatever the role.
    public class ApprovalResponseDTO
    {
        public int UserId { get; set; }
        // Student.Id or Trainer.Id: what the accept endpoints and profile pages use.
        public int ProfileId { get; set; }
        // "Student" or "Trainer".
        public required string Role { get; set; }
        public required string FirstName { get; set; }
        public required string LastName { get; set; }
        public required string Email { get; set; }
        public string? PhoneNumber { get; set; }
        public bool IsAccepted { get; set; }

        // The owner proved the e-mail address through a link.
        public bool EmailVerified { get; set; }
        // Verified, or an account from before verification existed. Only then can it be approved.
        public bool CanBeApproved { get; set; }
        public DateTime CreatedAt { get; set; }
        // Role-specific detail: grade level for students, specialization for trainers.
        public string? GradeLevel { get; set; }
        public string? Specialization { get; set; }
    }
}
