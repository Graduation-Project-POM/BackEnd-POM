namespace MIO.Core.DTOs.StudentDtos
{
    public class BasicStudentDTO
    {

        public int Id { get; set; }
        public required string GradeLevel { get; set; }
        public required string City { get; set; }
        public required string SchoolName { get; set; }
        public required string NationalId { get; set; }
        public int BankSolved { get; set; }
        public int ContestSolved { get; set; }
        public int TotalSolved { get; set; }
        /// <summary>Compatibility alias of <see cref="TotalSolved"/>.</summary>
        public int ProblemSolved { get; set; }
        /// <summary>Compatibility alias of <see cref="TotalPoints"/>.</summary>
        public int Score { get; set; }

        public int TotalPoints { get; set; }
        /// <summary>
        /// Global competition rank. 0 means "not ranked" (outside the ranking pool): the field
        /// is not nullable in this existing contract, so 0 is kept as its "no rank" value.
        /// </summary>
        public int Rank { get; set; }

        public DateOnly JoinYear { get; set; }
    }
}
