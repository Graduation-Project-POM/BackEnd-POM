namespace MIO.Core.DTOs.ContestDTOs;

public class ContestsStudentsResponseDTO
{
    public ICollection<ContestStudentDto> ContestStudents { get; set; } = [];
}

/// <summary>
/// One student of a contest: an actual participant, a legacy enrollment row, or both. A
/// plain DTO: database entities (and the personal data they carry) are never serialized.
/// </summary>
public class ContestStudentDto
{
    /// <summary>Id of the legacy enrollment row; 0 for a participant without one.</summary>
    public int Id { get; set; }
    public int StudentId { get; set; }
    public string StudentName { get; set; } = string.Empty;
    public int ContestId { get; set; }
    /// <summary>Distinct problems submitted in this contest (computed from the submissions).</summary>
    public int ProblemSolved { get; set; }
    /// <summary>Sum of this contest's grades (computed from the submissions).</summary>
    public int Score { get; set; }
    /// <summary>Legacy value of the enrollment row; 0 when there is none.</summary>
    public double TimeToFinishTheContest { get; set; }
    /// <summary>True when the student has at least one submission in the contest (P6-D07).</summary>
    public bool IsParticipant { get; set; }
}
