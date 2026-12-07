using System.ComponentModel.DataAnnotations;
using MIO.Core.DTOs.ProblemDTOs;
using MIO.Core.Enums;

public class CreateProblemDto
{
    [Required, MaxLength(255)]
    public string Title { get; set; }

    [MaxLength(20_000)]
    public string? Statement { get; set; }

    [MaxLength(5_000)]
    public string? Constraints { get; set; }

    public List<ProblemExampleDto>? Examples { get; set; }

    [Required]
    public Difficulty Difficulty { get; set; }

    [Required, MaxLength(255)]
    public string Topic { get; set; }

    public string? Solution { get; set; }
    
    [ MaxLength(500)]
    public string? PhotoFileKey { get; set; }

    
    public int TrainerID { get; set; }

    [Range(1, 1000, ErrorMessage = "Points must be between 1 and 1000.")]
    public int Points { get; set; } = 100;

    public bool IsBankVisible { get; set; } = true;
    [Required(ErrorMessage = "IsPublished is required. Choose Draft (false) or Publish (true).")]
    public bool? IsPublished { get; set; }

    public bool IsBankProblem { get; set; } = true;
}