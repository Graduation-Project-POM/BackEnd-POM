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
    public DateTime CreatedAt { get; set; }   // set from TimeProvider by the service (BUG-20)
    [Required]
    public DateTime? UpdatedAt { get; set; }   // set from TimeProvider by the service (BUG-20)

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

    // ── Version lineage ────────────────────────────────────────────────────
    // A problem whose content is frozen (it was used in a contest) is changed by
    // creating a new version: a separate problem row with its own id.
    //   - The first problem of a lineage is its root: OriginProblemId = null, VersionNumber = 1.
    //   - Every later version points at that root (never at another version) and has
    //     VersionNumber 2, 3, … unique within the lineage.
    // Lineage is informational: each version is a distinct problem for submissions,
    // contests and statistics.
    public int? OriginProblemId { get; set; }
    public Problem? OriginProblem { get; set; }
    public int VersionNumber { get; set; } = 1;
}