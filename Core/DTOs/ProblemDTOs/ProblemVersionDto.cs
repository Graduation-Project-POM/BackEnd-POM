namespace MIO.Core.DTOs.ProblemDTOs;

/// <summary>Result of creating a new version of a protected problem.</summary>
public class ProblemVersionDto
{
    /// <summary>Id of the new problem (the new version).</summary>
    public int Id { get; set; }
    /// <summary>The problem the version was created from.</summary>
    public int SourceProblemId { get; set; }
    /// <summary>Root of the lineage.</summary>
    public int OriginProblemId { get; set; }
    public int VersionNumber { get; set; }
    /// <summary>A new version always starts as an unpublished draft.</summary>
    public bool IsPublished { get; set; }
}
