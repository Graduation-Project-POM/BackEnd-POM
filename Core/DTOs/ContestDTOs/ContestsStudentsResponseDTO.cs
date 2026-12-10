namespace MIO.Core.DTOs.ContestDTOs;

public class ContestsStudentsResponseDTO
{
    public ICollection<ContestStudentDto> ContestStudents { get; set; } = [];
}

public class ContestStudentDto
{
    public int Id { get; set; }
    public int StudentId { get; set; }
    public string StudentName { get; set; } = string.Empty;
    public int ContestId { get; set; }
    public int ProblemSolved { get; set; }
    public int Score { get; set; }
    public double TimeToFinishTheContest { get; set; }
    public bool IsParticipant { get; set; }
}
