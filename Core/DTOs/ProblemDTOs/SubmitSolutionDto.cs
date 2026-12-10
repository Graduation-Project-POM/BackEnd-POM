using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.ProblemDTOs;

public class SubmitSolutionDto
{
    [MaxLength(20_000)]
    public string? SolutionText { get; set; }
    [MaxLength(500)]
    public string? PhotoFileKey { get; set; }

    // Required for contest submissions (POST /{id}/submit): the contest the student
    // is answering in. Ignored by Problem Bank submissions.
    public int? ContestId { get; set; }

    // OD-18, Problem Bank only (POST /{id}/bank-submit): true saves the solution as a draft,
    // visible to its author only. Omitted or false publishes it (the default). Ignored by
    // contest submissions, whose visibility to other students never depends on it (OD-13).
    public bool? SaveAsDraft { get; set; }
}