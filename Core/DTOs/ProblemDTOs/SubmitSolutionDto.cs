namespace MIO.Core.DTOs.ProblemDTOs;

public class SubmitSolutionDto
{
    public string? SolutionText { get; set; }
    public string? PhotoFileKey { get; set; }

    // Required for contest submissions (POST /{id}/submit): the contest the student
    // is answering in. Ignored by Problem Bank submissions.
    public int? ContestId { get; set; }
}