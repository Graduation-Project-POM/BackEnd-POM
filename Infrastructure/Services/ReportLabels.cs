using System.Globalization;
using MIO.Core.DTOs.ReportDTOs;

namespace MIO.Infrastructure.Services;

/// <summary>Localised display text for exports, taken from the labels the client sends (keys are the fallback).</summary>
internal sealed class ReportLabels(ReportExportRequest request)
{
    private static readonly string[] EnglishMonths = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    private static readonly string[] ArabicMonths = ["يناير", "فبراير", "مارس", "أبريل", "مايو", "يونيو", "يوليو", "أغسطس", "سبتمبر", "أكتوبر", "نوفمبر", "ديسمبر"];

    public bool Rtl => request.Rtl;

    private string Get(string key, string fallback) =>
        request.Labels.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

    public string Ui(string key, string fallback) => Get("ui." + key, fallback);
    public string Kpi(string key) => Get("kpi." + key, key);
    public string Basis(string key) => Get("basis." + key, key);
    public string ChartTitle(string key) => Get("charts." + key, key);
    public string Series(string key) => Get("series." + key, Get("charts." + key, key));
    public string Value(string key) => request.Values.TryGetValue(key, out var v) ? v : key;
    public string Column(string key) => request.Columns.FirstOrDefault(c => c.Key == key)?.Label is { Length: > 0 } l ? l : key;

    public string Number(decimal? value, string unit) => value is not { } v ? "—"
        : v.ToString("#,##0.#", CultureInfo.InvariantCulture) + (unit == "percent" ? "%" : "");

    public string KpiValue(KpiDto kpi) => kpi.Value is null ? "—"
        : kpi.Unit == "hours" ? Get("ui.hours", "{0} h").Replace("{0}", Number(kpi.Value, "count"))
        : Number(kpi.Value, kpi.Unit);

    /// <summary>A chart category as shown on screen. Spreadsheets pass formatDates: false to keep sortable ISO keys.</summary>
    public string Category(string key, string chart, bool formatDates = true)
    {
        if (!formatDates && key.Length >= 7 && char.IsDigit(key[0]) && key[4] == '-') return key;
        if (DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return $"{day.Day} {Month(day.Month)}";
        if (DateOnly.TryParseExact(key, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            return $"{Month(month.Month)} {month.Year % 100:00}";
        // In the grading chart "pending" means not yet graded; values.pending is the account wording.
        return chart == "gradingStatus" ? Series(key) : Value(key);
    }

    private string Month(int number) => (Rtl ? ArabicMonths : EnglishMonths)[number - 1];

    public string Cell(object? value, string column) => value switch
    {
        null => column == "rank" ? Ui("notRanked", "Not ranked") : "—",
        "" => "—",
        string s when column is "status" or "difficulty" or "source" or "published" or "role" or "emailVerification" => Value(s),
        string s => s,
        DateTime d => d.ToString(column is "startDate" or "date" ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        bool b => b ? "✓" : "✗",
        IFormattable f when column is "joinYear" or "familyId" => f.ToString(null, CultureInfo.InvariantCulture),
        IFormattable f => (column == "rank" ? "#" : "")
            + Convert.ToDecimal(f, CultureInfo.InvariantCulture).ToString("#,##0.#", CultureInfo.InvariantCulture)
            + (column is "participationRate" or "avgScoreWeighted" ? "%" : ""),
        _ => value.ToString() ?? "",
    };
}
