using MIO.Core.Enums;

namespace MIO.Core.DTOs.ProblemDTOs;

public class ProblemResponseDTO
{
    public int ID { get; set; }
    public required string Title { get; set; }
    public string? Statement { get; set; }   // not set in contest problem summaries
    public string? Constraints { get; set; }
    public List<ProblemExampleDto>? Examples { get; set; }
    public Difficulty Difficulty { get; set; }
    public required string Topic { get; set; }
    [MIO.Core.Settings.MediaReference("Problem")] public string? PhotoUrl { get; set; }
    public bool IsPublished { get; set; }

    public string? PublisherName { get; set; }
    public bool CanModify { get; set; }

    public int Points { get; set; }
    public int SolvedCount { get; set; }

    // What deleting the problem would also remove (bank + contest submissions,
    // and all discussion messages including replies).
    public int SubmissionCount { get; set; }
    public int CommentCount { get; set; }

    // Version lineage (informational): the root problem this one derives from, and
    // its number within that lineage. A root has OriginProblemId = null and version 1.
    public int? OriginProblemId { get; set; }
    public int VersionNumber { get; set; } = 1;

    // True when the content is frozen because a contest relies on it. A protected
    // problem cannot be edited; changes are made by creating a new version.
    public bool IsProtected { get; set; }

    // True for a student while a contest they are taking part in uses this problem:
    // its problem-bank solutions and discussion are unavailable until that contest is over.
    public bool BankRestricted { get; set; }
}