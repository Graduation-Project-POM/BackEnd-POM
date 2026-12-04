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
    public string Title { get; set; }

    public string Statement { get; set; }


    public string? Constraints { get; set; }
    public string? Examples { get; set; }

    public Difficulty Difficulty { get; set; }

    [MaxLength(255)]
    public string Topic { get; set; }


    [MaxLength(500)]
    public string? PhotoFileKey { get; set; }
    [Required]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [Required]
    public DateTime? UpdatedAt { get; set; }= DateTime.UtcNow;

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

    // Soft delete: a problem that has submissions is never hard-deleted (that would
    // cascade away student work and grades). It is hidden from problem lists and
    // closed to new submissions, but its submissions, grades and contest results stay.
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
}