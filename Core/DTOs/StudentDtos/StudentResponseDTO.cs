using MIO.Core.DTOs.UserDtos;

namespace MIO.Core.DTOs.StudentDTO
{
    public class StudentResponseDTO
    {
        public int Id { get; set; }
        public required string GradeLevel { get; set; }
        public required string City { get; set; }
        public required string SchoolName { get; set; }
        // Null when the caller is not allowed to see it (another student's profile).
        public string? NationalId { get; set; }
        // Statistics (Phase 6, REQ-09). All null when the caller may not see the student's
        // results (OD-44). Global scope; see STATISTICS_AND_COUNTERS_DESIGN.md.
        /// <summary>Distinct problems with a published Problem Bank solution.</summary>
        public int? BankSolved { get; set; }
        /// <summary>Distinct problems with a submission in a contest that is not cancelled.</summary>
        public int? ContestSolved { get; set; }
        /// <summary>Distinct problems of both sources together (not their sum).</summary>
        public int? TotalSolved { get; set; }
        /// <summary>Compatibility alias of <see cref="TotalSolved"/>.</summary>
        public int? ProblemSolved { get; set; }
        /// <summary>Compatibility alias of <see cref="TotalPoints"/> (the legacy column is not used).</summary>
        public int? Score { get; set; }

        /// <summary>Sum of grades in contests that are not cancelled.</summary>
        public int? TotalPoints { get; set; }
        /// <summary>Global competition rank; null outside the ranking pool (P6-D05).</summary>
        public int? Rank { get; set; }

        // Average grade (owner decision 2026-12-09): graded contest submissions in contests
        // that are not cancelled, earned points against maximum points. Bank work never counts.
        /// <summary>Number of graded contest submissions that count.</summary>
        public int? GradedCount { get; set; }
        /// <summary>Sum of their grades.</summary>
        public int? GradedPoints { get; set; }
        /// <summary>Sum of their problems' maximum points.</summary>
        public int? GradedMaxPoints { get; set; }
        /// <summary>GradedPoints / GradedMaxPoints in percent (one decimal); null when nothing is graded.</summary>
        public decimal? AverageGradePercent { get; set; }

        public DateOnly? JoinYear { get; set; }
        public bool IsAccepted { get; set; }
        public required BasicUserDTO BasicUser { get; set; }
    }
}
