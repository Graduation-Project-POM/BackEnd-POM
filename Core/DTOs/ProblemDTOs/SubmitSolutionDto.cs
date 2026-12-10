using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.ProblemDTOs;

public class SubmitSolutionDto
{
    [MaxLength(20_000)]
    public string? SolutionText { get; set; }
    [MaxLength(500)]
    public string? PhotoFileKey { get; set; }

    public int? ContestId { get; set; }

    public bool? SaveAsDraft { get; set; }
}