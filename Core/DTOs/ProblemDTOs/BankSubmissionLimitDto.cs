namespace MIO.Core.DTOs.ProblemDTOs;

public class BankSubmissionLimitDto
{
    public int ProblemId { get; set; }
    public int Limit { get; set; }
    public int Used { get; set; }
    public int Remaining { get; set; }
}
