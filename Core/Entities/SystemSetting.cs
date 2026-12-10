namespace MIO.Core.Entities;

/// <summary>
/// One persistent, administrator-managed setting (M-07). The key is the primary key,
/// so a setting can exist only once. Only keys known to SystemSettingsService are read
/// or written; nothing else in the table is ever exposed.
/// </summary>
public class SystemSetting
{
    public string Key { get; set; } = string.Empty;

    /// <summary>Invariant-culture text of the value; validated by SystemSettingsService on every read and write.</summary>
    public string Value { get; set; } = string.Empty;

    public DateTime UpdatedAt { get; set; }

    /// <summary>Administrator who made the last change; null for the seeded default.</summary>
    public int? UpdatedByUserId { get; set; }
}

public static class SystemSettingKeys
{
    public const string BankSubmissionLimit = "ProblemBank.MaxSubmissionsPerStudentPerProblem";
}
