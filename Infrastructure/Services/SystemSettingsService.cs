using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>
/// Persistent system settings (M-07, D-01, D-02, OD-32). Only the keys defined here are
/// read or written; the table is never listed or exposed as a whole. Values are read from
/// the database on every use (no cache), so a change applies to the next request on every
/// application instance.
/// </summary>
public class SystemSettingsService
{
    public const int DefaultBankSubmissionLimit = 5;
    public const int MinBankSubmissionLimit = 1;
    public const int MaxBankSubmissionLimit = 100;

    private readonly AppDbContext _db;
    private readonly TimeProvider _time;
    private readonly ILogger<SystemSettingsService> _logger;

    public SystemSettingsService(AppDbContext db, TimeProvider time, ILogger<SystemSettingsService> logger)
    {
        _db = db;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// The configured bank submission limit. A missing row means the approved default (5).
    /// A stored value that is not a valid limit is never guessed around: submissions are
    /// refused until an administrator stores a valid value.
    /// </summary>
    public async Task<int> GetBankSubmissionLimitAsync()
    {
        var stored = await _db.SystemSettings.AsNoTracking()
            .Where(s => s.Key == SystemSettingKeys.BankSubmissionLimit)
            .Select(s => s.Value)
            .FirstOrDefaultAsync();

        if (stored == null) return DefaultBankSubmissionLimit;

        if (int.TryParse(stored, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) &&
            limit is >= MinBankSubmissionLimit and <= MaxBankSubmissionLimit)
            return limit;

        _logger.LogError("System setting {Key} holds an invalid value; bank submissions are refused until it is corrected.",
            SystemSettingKeys.BankSubmissionLimit);
        throw new AppException("SETTING_INVALID",
            "The submission limit is not configured correctly. Please contact an administrator.",
            StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Stores a new limit. Changes nothing else: no submission is read, hidden or removed (D-02).</summary>
    public async Task<int> SetBankSubmissionLimitAsync(int value, int adminUserId)
    {
        if (value is < MinBankSubmissionLimit or > MaxBankSubmissionLimit)
            throw InvalidLimit();

        var now = _time.GetUtcNow().UtcDateTime;
        var text = value.ToString(CultureInfo.InvariantCulture);

        // One statement: update the row, or create it if an earlier deployment never seeded it.
        // The primary key makes a second row impossible; HOLDLOCK serialises two first writers.
        await _db.Database.ExecuteSqlInterpolatedAsync($@"
MERGE SystemSettings WITH (HOLDLOCK) AS t
USING (SELECT {SystemSettingKeys.BankSubmissionLimit} AS [Key]) AS s ON t.[Key] = s.[Key]
WHEN MATCHED THEN UPDATE SET [Value] = {text}, UpdatedAt = {now}, UpdatedByUserId = {adminUserId}
WHEN NOT MATCHED THEN INSERT ([Key], [Value], UpdatedAt, UpdatedByUserId) VALUES (s.[Key], {text}, {now}, {adminUserId});");

        _logger.LogInformation("System setting {Key} changed to {Value} by user {UserId}.",
            SystemSettingKeys.BankSubmissionLimit, value, adminUserId);
        return value;
    }

    /// <summary>
    /// Reads the limit from a JSON body. Only a JSON integer is accepted: missing, null,
    /// strings, fractions, zero, negatives and values outside 1–100 are refused.
    /// </summary>
    public static int ParseBankSubmissionLimit(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("maxSubmissionsPerStudentPerProblem", out var value) &&
            !body.TryGetProperty("MaxSubmissionsPerStudentPerProblem", out value))
            throw InvalidLimit();

        if (value.ValueKind != JsonValueKind.Number)
            throw InvalidLimit();

        // GetRawText keeps "5.0" and "5e0" distinguishable from "5": only plain digits pass.
        var raw = value.GetRawText();
        if (raw.Length > 4 || !raw.All(char.IsAsciiDigit) || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var limit))
            throw InvalidLimit();

        if (limit is < MinBankSubmissionLimit or > MaxBankSubmissionLimit)
            throw InvalidLimit();
        return limit;
    }

    private static AppException InvalidLimit() => new("INVALID_SETTING_VALUE",
        $"The submission limit must be a whole number from {MinBankSubmissionLimit} to {MaxBankSubmissionLimit}.",
        StatusCodes.Status400BadRequest);
}
