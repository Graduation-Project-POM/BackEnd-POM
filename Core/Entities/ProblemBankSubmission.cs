using MIO.Core.Entities;

namespace MIO2.Core.Entities;

public class ProblemBankSubmission
{
    public int Id { get; set; }

    public int ProblemId { get; set; }
    public Problem Problem { get; set; } = null!;

    public int StudentId { get; set; }
    public Student Student { get; set; } = null!;

    public string? SolutionText { get; set; }
    public string? SolutionPhotoKey { get; set; }

    public DateTime SubmittedAt { get; set; }   // set from TimeProvider by the service (BUG-20)

    public bool IsPublished { get; set; } = true;
}
