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
        public int ProblemSolved { get; set; }
        public int Score { get; set; }

        public int TotalPoints { get; set; }
        public int Rank { get; set; }

        public DateOnly JoinYear { get; set; }
    }
}
