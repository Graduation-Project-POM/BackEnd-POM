namespace MIO.Core.DTOs.ProblemDTOs;

public class ProblemVersionDto
{
    public int Id { get; set; }
    public int SourceProblemId { get; set; }
    public int OriginProblemId { get; set; }
    public int VersionNumber { get; set; }
    public bool IsPublished { get; set; }
}
