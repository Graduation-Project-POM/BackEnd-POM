namespace MIO.Core.DTOs.ProblemDTOs;

/// <summary>How much of the bank submission limit the current student has used for one problem.</summary>
public class BankSubmissionLimitDto
{
    public int ProblemId { get; set; }
    public int Limit { get; set; }
    /// <summary>Drafts and published submissions together (D-03).</summary>
    public int Used { get; set; }
    public int Remaining { get; set; }
}
