using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.ProblemDTOs;

public class GradeSubmissionDto
{
    [Range(0, 1000)]
    public int? Grade { get; set; }

    [MaxLength(4_000)]
    public string? Feedback { get; set; }
}
