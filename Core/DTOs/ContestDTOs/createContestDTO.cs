using System.ComponentModel.DataAnnotations;
using MIO.Core.Enums;

namespace MIO.Core.DTOs.ContestDTOs;

public class createContestDTO
{
    [Required]
    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;
    [MaxLength(2000)]
    public string? Description { get; set; }

    [Required]
    public ContestStatus Status { get; set; } = ContestStatus.Upcoming;
    public Difficulty Difficulty { get; set; } = Difficulty.Medium;
    public ICollection<int> ProblemIds { get; set; } = [];
    [Required]
    public DateTime? StartAt { get; set; }
    [Required]
    public DateTime? EndAt { get; set; }

    // A contest must be assigned to exactly one group on creation. Required.
    [Required]
    public int GroupId { get; set; }
}