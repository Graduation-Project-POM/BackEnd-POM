using MIO.Core.Enums;

namespace MIO.Core.DTOs.ProblemDTOs;

public class ProblemResponseDTO
{
    public int ID { get; set; }
    public required string Title { get; set; }
    public string? Statement { get; set; }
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

    public int SubmissionCount { get; set; }
    public int CommentCount { get; set; }

    public int? OriginProblemId { get; set; }
    public int VersionNumber { get; set; } = 1;

    public bool IsProtected { get; set; }

    public bool BankRestricted { get; set; }
}