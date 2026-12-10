using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO2.Core.Entities;

public class Problem
{
    [Key]
    public int ID { get; set; }

    [Required, MaxLength(255)]
    public required string Title { get; set; }

    public required string Statement { get; set; }


    public string? Constraints { get; set; }
    public string? Examples { get; set; }

    public Difficulty Difficulty { get; set; }

    [MaxLength(255)]
    public required string Topic { get; set; }


    [MaxLength(500)]
    public string? PhotoFileKey { get; set; }
    [Required]
    public DateTime CreatedAt { get; set; }
    [Required]
    public DateTime? UpdatedAt { get; set; }

    public bool IsPublished { get; set; }


    public int Points { get; set; } = 100;

    public int SolvedCount { get; set; }

    public bool IsBankVisible { get; set; } = true;
 
    public bool IsBankProblem { get; set; }


    public int? TrainerID { get; set; }

    [ForeignKey(nameof(TrainerID))]
    public Trainer? Trainer { get; set; }
    
    public ICollection<Contest> Contests { get; set; } = [];
    public ICollection<ProblemStudent> ProblemStudents { get; set; } = [];

    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }

    public int? OriginProblemId { get; set; }
    public Problem? OriginProblem { get; set; }
    public int VersionNumber { get; set; } = 1;
}