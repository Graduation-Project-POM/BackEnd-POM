using MIO.Core.DTOs.UserDtos;

namespace MIO.Core.DTOs.StudentDTO
{
    public class StudentResponseDTO
    {
        public int Id { get; set; }
        public required string GradeLevel { get; set; }
        public required string City { get; set; }
        public required string SchoolName { get; set; }
        public string? NationalId { get; set; }
        public int? BankSolved { get; set; }
        public int? ContestSolved { get; set; }
        public int? TotalSolved { get; set; }
        public int? ProblemSolved { get; set; }
        public int? Score { get; set; }

        public int? TotalPoints { get; set; }
        public int? Rank { get; set; }

        public int? GradedCount { get; set; }
        public int? GradedPoints { get; set; }
        public int? GradedMaxPoints { get; set; }
        public decimal? AverageGradePercent { get; set; }

        public DateOnly? JoinYear { get; set; }
        public bool IsAccepted { get; set; }
        public required BasicUserDTO BasicUser { get; set; }
    }
}
