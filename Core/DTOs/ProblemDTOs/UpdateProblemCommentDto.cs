using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.ProblemDTOs;

public class UpdateProblemCommentDto
{
    [MaxLength(4000)]
    public string? Body { get; set; }

    [MaxLength(500)]
    public string? PhotoFileKey { get; set; }
}
