namespace MIO.Core.DTOs.UserDtos
{
    public class ApprovalResponseDTO
    {
        public int UserId { get; set; }
        public int ProfileId { get; set; }
        public required string Role { get; set; }
        public required string FirstName { get; set; }
        public required string LastName { get; set; }
        public required string Email { get; set; }
        public string? PhoneNumber { get; set; }
        public bool IsAccepted { get; set; }

        public bool EmailVerified { get; set; }
        public bool CanBeApproved { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? GradeLevel { get; set; }
        public string? Specialization { get; set; }
    }
}
