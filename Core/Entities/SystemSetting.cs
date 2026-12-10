namespace MIO.Core.Entities;

public class SystemSetting
{
    public string Key { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public DateTime UpdatedAt { get; set; }

    public int? UpdatedByUserId { get; set; }
}

public static class SystemSettingKeys
{
    public const string BankSubmissionLimit = "ProblemBank.MaxSubmissionsPerStudentPerProblem";
}
