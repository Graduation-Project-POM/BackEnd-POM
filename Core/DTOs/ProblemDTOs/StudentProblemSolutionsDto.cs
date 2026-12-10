namespace MIO.Core.DTOs.ProblemDTOs;

public class SubmissionListsDto
{
    public List<BankSubmissionResponseDto> BankSubmissions { get; set; } = new();
    public List<SubmissionResponseDto> ContestSubmissions { get; set; } = new();
}

public class StudentProblemSolutionsDto
{
    public int ProblemId { get; set; }
    public SubmissionListsDto Mine { get; set; } = new();
    public SubmissionListsDto? Others { get; set; }

    public bool BankRestricted { get; set; }
}
