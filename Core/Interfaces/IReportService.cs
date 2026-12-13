using MIO.Core.DTOs.ReportDTOs;

namespace MIO.Core.Interfaces;

public interface IReportService
{
    public static readonly string[] Sections =
        ["overview", "students", "trainers", "groups", "contests", "problems", "submissions", "accounts"];

    Task<ReportFilterOptionsDto> GetFilterOptionsAsync(CancellationToken ct);

    Task<ReportDto> GetAsync(string section, ReportFilter filter, CancellationToken ct);

    /// <summary>The full filtered dataset (no page cap) for export; throws EXPORT_TOO_LARGE past the export limit.</summary>
    Task<ReportDto> GetForExportAsync(string section, ReportFilter filter, int maxRows, CancellationToken ct);
}
