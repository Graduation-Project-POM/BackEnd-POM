using MIO2.Core.Entities;

namespace MIO.Core.Entities
{
    public class Student
    {
        public int Id { get; set; }

        public required string GradeLevel { get; set; }
        public required string City { get; set; }
        public required string SchoolName { get; set; }
        public required string NationalId { get; set; }
        public int ProblemSolved { get; set; } = 0;
        public int Score { get; set; } = 0;

        public int TotalPoints { get; set; } = 0;
        public DateOnly JoinYear { get; set; }   // set from TimeProvider (UTC date) when the profile is created (BUG-20)
        public bool IsAccepted { get; set; }= false;

        public int UserId { get; set; }
        public User User { get; set; } = null!;
        
        public ICollection<ContestStudent> ContestStudents { get; set; } = [];
        public ICollection<GroupStudent> GroupStudents { get; set; } = [];
        public ICollection<ProblemStudent> ProblemStudents { get; set; } = [];
    }
}
