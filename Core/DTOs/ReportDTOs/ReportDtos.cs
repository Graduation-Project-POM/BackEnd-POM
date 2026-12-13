using MIO.Core.Enums;

namespace MIO.Core.DTOs.ReportDTOs;

/// <summary>
/// Filters shared by every report. Dates are calendar days interpreted as UTC; the reporting period is
/// [From 00:00, To + 1 day 00:00) in UTC. Filters that do not apply to a section are ignored by that section.
/// </summary>
public class ReportFilter
{
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public string? City { get; set; }
    public string? School { get; set; }
    public string? Grade { get; set; }
    public int? GroupId { get; set; }
    public int? TrainerId { get; set; }
    public int? ContestId { get; set; }
    /// <summary>active | inactive | pending (see ReportService for the definitions).</summary>
    public string? AccountStatus { get; set; }
    /// <summary>Problem category. The data model only has the free-text Topic field.</summary>
    public string? Topic { get; set; }
    public Difficulty? Difficulty { get; set; }

    public string? View { get; set; }
    public string? Search { get; set; }
    public string? SortBy { get; set; }
    public string? SortDir { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

public sealed record ReportPeriodDto(DateTime? FromUtc, DateTime? ToUtcExclusive, string Granularity);

/// <summary>
/// Basis says what a figure is measured over: "snapshot" (state now), "period" (activity inside the reporting
/// period; the whole history when no period is given) or "lifetime" (stored cumulative values, not date-filtered).
/// A null Value means the metric is unavailable (e.g. a rate with an empty denominator), which is not the same as 0.
/// </summary>
public sealed record KpiDto(string Key, decimal? Value, string Unit, string Basis);

public sealed record PointDto(string Key, decimal? Value);

public sealed record SeriesDto(string Key, List<PointDto> Points);

/// <summary>Type is donut | bar | line. Categories are stable keys that the client localises.</summary>
public sealed record ChartDto(string Key, string Type, string Unit, List<SeriesDto> Series);

public sealed record TableDto(List<string> Columns, List<List<object?>> Rows, int Total, int Page, int PageSize);

public sealed record ReportDto(
    string Section,
    string View,
    ReportPeriodDto Period,
    DateTime GeneratedAtUtc,
    List<KpiDto> Kpis,
    List<ChartDto> Charts,
    TableDto? Table);

public sealed class ExportColumn
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class ReportExportRequest
{
    /// <summary>csv | xlsx | pdf</summary>
    public string Format { get; set; } = "csv";
    public ReportFilter Filter { get; set; } = new();
    /// <summary>Localised column headers chosen by the client, keyed by table column.</summary>
    public List<ExportColumn> Columns { get; set; } = [];
    /// <summary>Localised display text for raw string values (status keys etc.).</summary>
    public Dictionary<string, string> Values { get; set; } = [];
    public string? Title { get; set; }
    public string? PeriodLabel { get; set; }
    public bool Rtl { get; set; }
    /// <summary>Localised names of indicators, charts, series and fixed captions, keyed "kpi.*", "charts.*", "series.*", "basis.*", "ui.*".</summary>
    public Dictionary<string, string> Labels { get; set; } = [];
    /// <summary>One localised line per active filter, search term or view, as shown on screen.</summary>
    public List<string> Filters { get; set; } = [];
}

public sealed record OptionDto(int Id, string Name);

/// <summary>Values for the report filter drop-downs (lists are capped; newest/alphabetical first).</summary>
public sealed record ReportFilterOptionsDto(
    List<string> Cities, List<string> Schools, List<string> Grades, List<string> Topics,
    List<OptionDto> Groups, List<OptionDto> Trainers, List<OptionDto> Contests);

public sealed record ReportFile(byte[] Content, string ContentType, string FileName);
