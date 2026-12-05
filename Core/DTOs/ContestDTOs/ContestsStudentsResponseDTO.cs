namespace MIO.Core.DTOs.ContestDTOs;

public class ContestsStudentsResponseDTO
{
    public ICollection<ContestStudentDto> ContestStudents { get; set; } = [];
}

/// <summary>
/// One enrollment row of a contest. A plain DTO: database entities (and the personal
/// data they carry) are never serialized.
/// </summary>
public class ContestStudentDto
{
    public int Id { get; set; }
    public int StudentId { get; set; }
    public string StudentName { get; set; } = string.Empty;
    public int ContestId { get; set; }
    public int ProblemSolved { get; set; }
    public int Score { get; set; }
    public double TimeToFinishTheContest { get; set; }
}
