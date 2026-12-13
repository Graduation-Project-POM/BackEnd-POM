using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using MIO.Core.DTOs.ReportDTOs;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>
/// Renders a report to CSV (UTF-8 with BOM, so Excel reads Arabic correctly), a real .xlsx, or a PDF (ReportPdf).
/// Table reports export their full filtered table; the overview has no table and exports its indicators and charts.
/// Every spreadsheet text cell is neutralised against spreadsheet formula injection. Headers and displayed values use the
/// localised text supplied by the client; keys are used when no text is given.
/// </summary>
public static class ReportExporter
{
    private const int MaxColumns = 60;
    private const int MaxLabel = 200;
    private const int MaxValues = 500;
    private const int MaxFilters = 20;
    private const int MaxFilterLine = 300;

    /// <summary>A PDF is laid out in memory page by page, so it takes fewer rows than a spreadsheet.</summary>
    public const int PdfRowLimit = 5_000;

    public static int RowLimit(ReportExportRequest request) =>
        string.Equals(request.Format, "pdf", StringComparison.OrdinalIgnoreCase) ? PdfRowLimit : ReportService.ExportLimit;

    public static ReportFile Build(ReportDto report, ReportExportRequest request, DateTime nowUtc)
    {
        Validate(request);

        var table = report.Table;
        var labels = request.Columns.Where(c => !string.IsNullOrWhiteSpace(c.Key)).GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First().Label);
        var headers = table?.Columns.Select(c => labels.TryGetValue(c, out var l) && !string.IsNullOrWhiteSpace(l) ? l : c).ToList() ?? [];
        var stamp = nowUtc.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        var name = $"report-{report.Section}-{stamp}";

        return request.Format.ToLowerInvariant() switch
        {
            "csv" => new ReportFile(table == null ? SummaryCsv(report, request, nowUtc) : Csv(headers, table, request),
                "text/csv; charset=utf-8", name + ".csv"),
            "xlsx" => new ReportFile(table == null ? SummaryXlsx(report, request, nowUtc) : Xlsx(report, headers, table, request, nowUtc),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name + ".xlsx"),
            _ => new ReportFile(ReportPdf.Render(report, request), "application/pdf", name + ".pdf"),
        };
    }

    /// <summary>Rejects an unusable request. Public so it can run before any query does.</summary>
    public static void Validate(ReportExportRequest r)
    {
        if (r.Format is null || r.Format.ToLowerInvariant() is not ("csv" or "xlsx" or "pdf"))
            throw new AppException("INVALID_FORMAT", "format must be csv, xlsx or pdf.", StatusCodes.Status400BadRequest);
        if (r.Columns is null || r.Values is null || r.Labels is null || r.Filters is null ||
            r.Columns.Count > MaxColumns || r.Values.Count > MaxValues || r.Labels.Count > MaxValues || r.Filters.Count > MaxFilters ||
            r.Columns.Any(c => c?.Key is null || c.Label is null || c.Key.Length > MaxLabel || c.Label.Length > MaxLabel) ||
            r.Values.Concat(r.Labels).Any(v => v.Value is null || v.Key.Length > MaxLabel || v.Value.Length > MaxLabel) ||
            r.Filters.Any(f => f is null || f.Length > MaxFilterLine) ||
            (r.Title?.Length ?? 0) > MaxLabel || (r.PeriodLabel?.Length ?? 0) > MaxLabel)
            throw new AppException("INVALID_EXPORT", "The export request is too large.", StatusCodes.Status400BadRequest);
    }

    /// <summary>Prefixes text that a spreadsheet could execute as a formula (= + - @ tab CR).</summary>
    public static string Safe(string text)
    {
        if (text.Length == 0) return text;
        return text[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + text : text;
    }

    /// <summary>Columns whose string cells are stable keys (not user text) and may be shown as localised labels.</summary>
    private static readonly HashSet<string> EnumColumns = ["status", "difficulty", "source", "published", "role", "emailVerification"];

    private static string Display(string text, string column, Dictionary<string, string> display) =>
        EnumColumns.Contains(column) && display.TryGetValue(text, out var label) ? label : text;

    private static string Text(object? value, string column, Dictionary<string, string> display)
    {
        switch (value)
        {
            case null: return "";
            case string s: return Safe(Display(s, column, display));
            case DateTime dt: return dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            case bool b: return b ? "true" : "false";
            case IFormattable f: return f.ToString(null, CultureInfo.InvariantCulture);
            default: return Safe(value.ToString() ?? "");
        }
    }

    private static string CsvCell(string s) =>
        s.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static byte[] Csv(List<string> headers, TableDto table, ReportExportRequest r)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(',', headers.Select(h => CsvCell(Safe(h))))).Append("\r\n");
        foreach (var row in table.Rows)
            sb.Append(string.Join(',', row.Select((v, i) => CsvCell(Text(v, table.Columns[i], r.Values))))).Append("\r\n");
        return new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }

    private static byte[] Xlsx(ReportDto report, List<string> headers, TableDto table, ReportExportRequest r, DateTime now)
    {
        using var wb = new XLWorkbook();
        var sheetName = new string((r.Title ?? report.Section).Where(c => !"[]:*?/\\".Contains(c)).ToArray());
        var ws = wb.Worksheets.Add(string.IsNullOrWhiteSpace(sheetName) ? report.Section : sheetName[..Math.Min(31, sheetName.Length)]);
        ws.RightToLeft = r.Rtl;

        var line = 1;
        if (!string.IsNullOrWhiteSpace(r.Title)) { ws.Cell(line, 1).SetValue(Safe(r.Title)).Style.Font.SetBold().Font.SetFontSize(14); line++; }
        if (!string.IsNullOrWhiteSpace(r.PeriodLabel)) { ws.Cell(line, 1).SetValue(Safe(r.PeriodLabel)); line++; }
        if (r.Filters.Count > 0) { ws.Cell(line, 1).SetValue(Safe(string.Join(" | ", r.Filters))); line++; }
        ws.Cell(line, 1).SetValue(Stamp(now)); line += 2;

        var headerRow = line;
        for (var c = 0; c < headers.Count; c++)
        {
            var cell = ws.Cell(headerRow, c + 1);
            cell.SetValue(Safe(headers[c]));
            cell.Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#F3F4F6"));
        }

        for (var i = 0; i < table.Rows.Count; i++)
        {
            for (var c = 0; c < table.Rows[i].Count; c++)
            {
                var cell = ws.Cell(headerRow + 1 + i, c + 1);
                switch (table.Rows[i][c])
                {
                    case null: break;
                    case string s: cell.SetValue(Safe(Display(s, table.Columns[c], r.Values))); break;
                    case DateTime dt: cell.SetValue(dt); cell.Style.DateFormat.Format = "yyyy-mm-dd hh:mm"; break;
                    case bool b: cell.SetValue(b); break;
                    case int n: cell.SetValue(n); break;
                    case long n: cell.SetValue(n); break;
                    case decimal n: cell.SetValue(n); break;
                    case double n: cell.SetValue(n); break;
                    default: cell.SetValue(Safe(Text(table.Rows[i][c], table.Columns[c], r.Values))); break;
                }
            }
        }

        if (table.Rows.Count > 0) ws.Range(headerRow, 1, headerRow + table.Rows.Count, Math.Max(1, headers.Count)).SetAutoFilter();
        ws.SheetView.FreezeRows(headerRow);
        ws.Columns().AdjustToContents(headerRow, headerRow + Math.Min(table.Rows.Count, 200), 8, 60);

        return Save(wb);
    }

    private static byte[] Save(XLWorkbook wb)
    {
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static string Stamp(DateTime now) => now.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ reports without a table (overview)

    private static string UnitSign(string unit) => unit switch { "percent" => "%", "hours" => "h", _ => "" };

    private sealed record Figure(string Chart, string Series, string Category, decimal? Value, string Unit);

    private static IEnumerable<Figure> Figures(ReportDto report, ReportLabels text) =>
        from chart in report.Charts
        from series in chart.Series
        from point in series.Points
        select new Figure(text.ChartTitle(chart.Key), text.Series(series.Key), text.Category(point.Key, chart.Key, formatDates: false),
            point.Value, chart.Unit);

    /// <summary>Three blank-line separated blocks: what was asked, the indicators, then every chart value.</summary>
    private static byte[] SummaryCsv(ReportDto report, ReportExportRequest r, DateTime now)
    {
        var text = new ReportLabels(r);
        var sb = new StringBuilder();
        void Row(params string[] cells) => sb.Append(string.Join(',', cells.Select(c => CsvCell(Safe(c))))).Append("\r\n");
        // Numbers are written as numbers; a leading minus must not be mistaken for a formula prefix.
        string Number(decimal? v) => v?.ToString(CultureInfo.InvariantCulture) ?? text.Ui("unavailable", "Unavailable");

        Row(text.Ui("report", "Report"), r.Title ?? report.Section);
        Row(text.Ui("generatedAt", "Generated (UTC)"), Stamp(now));
        Row(text.Ui("period", "Reporting period"), r.PeriodLabel ?? "");
        foreach (var filter in r.Filters) Row(text.Ui("filter", "Filter"), filter);
        Row();
        Row(text.Ui("indicator", "Indicator"), text.Ui("value", "Value"), text.Ui("unit", "Unit"), text.Ui("basis", "Basis"));
        foreach (var kpi in report.Kpis) Row(text.Kpi(kpi.Key), Number(kpi.Value), UnitSign(kpi.Unit), text.Basis(kpi.Basis));
        Row();
        Row(text.Ui("chart", "Chart"), text.Ui("series", "Series"), text.Ui("category", "Category"), text.Ui("value", "Value"), text.Ui("unit", "Unit"));
        foreach (var f in Figures(report, text)) Row(f.Chart, f.Series, f.Category, Number(f.Value), UnitSign(f.Unit));
        return new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }

    /// <summary>One worksheet each for the request, the indicators and the chart values.</summary>
    private static byte[] SummaryXlsx(ReportDto report, ReportExportRequest r, DateTime now)
    {
        var text = new ReportLabels(r);
        using var wb = new XLWorkbook();

        IXLWorksheet Sheet(string key, string fallback)
        {
            var name = new string(text.Ui(key, fallback).Where(c => !"[]:*?/\\".Contains(c)).ToArray());
            name = string.IsNullOrWhiteSpace(name) || wb.Worksheets.Contains(name) ? fallback : name[..Math.Min(31, name.Length)];
            var sheet = wb.Worksheets.Add(name);
            sheet.RightToLeft = r.Rtl;
            return sheet;
        }

        static void Header(IXLWorksheet sheet, params string[] cells)
        {
            for (var c = 0; c < cells.Length; c++)
            {
                var cell = sheet.Cell(1, c + 1);
                cell.SetValue(Safe(cells[c]));
                cell.Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#F3F4F6"));
            }
            sheet.SheetView.FreezeRows(1);
        }

        void Number(IXLCell cell, decimal? value, string unit)
        {
            if (value is not { } v) { cell.SetValue(Safe(text.Ui("unavailable", "Unavailable"))); return; }
            cell.SetValue(v);
            cell.Style.NumberFormat.Format = (v == decimal.Truncate(v) ? "#,##0" : "#,##0.0") + (unit == "percent" ? "\"%\"" : "");
        }

        var summary = Sheet("sheetSummary", "Summary");
        var lines = new List<(string, string)>
        {
            (text.Ui("report", "Report"), r.Title ?? report.Section),
            (text.Ui("generatedAt", "Generated (UTC)"), Stamp(now)),
            (text.Ui("period", "Reporting period"), r.PeriodLabel ?? ""),
        };
        lines.AddRange(r.Filters.Select(f => (text.Ui("filter", "Filter"), f)));
        for (var i = 0; i < lines.Count; i++)
        {
            summary.Cell(i + 1, 1).SetValue(Safe(lines[i].Item1)).Style.Font.SetBold();
            summary.Cell(i + 1, 2).SetValue(Safe(lines[i].Item2));
        }

        var indicators = Sheet("sheetIndicators", "Indicators");
        Header(indicators, text.Ui("indicator", "Indicator"), text.Ui("value", "Value"), text.Ui("unit", "Unit"), text.Ui("basis", "Basis"));
        for (var i = 0; i < report.Kpis.Count; i++)
        {
            var kpi = report.Kpis[i];
            indicators.Cell(i + 2, 1).SetValue(Safe(text.Kpi(kpi.Key)));
            Number(indicators.Cell(i + 2, 2), kpi.Value, kpi.Unit);
            indicators.Cell(i + 2, 3).SetValue(Safe(UnitSign(kpi.Unit)));
            indicators.Cell(i + 2, 4).SetValue(Safe(text.Basis(kpi.Basis)));
        }

        var charts = Sheet("sheetCharts", "Chart data");
        Header(charts, text.Ui("chart", "Chart"), text.Ui("series", "Series"), text.Ui("category", "Category"), text.Ui("value", "Value"));
        var row = 2;
        foreach (var f in Figures(report, text))
        {
            charts.Cell(row, 1).SetValue(Safe(f.Chart));
            charts.Cell(row, 2).SetValue(Safe(f.Series));
            charts.Cell(row, 3).SetValue(Safe(f.Category));
            Number(charts.Cell(row, 4), f.Value, f.Unit);
            row++;
        }

        foreach (var sheet in wb.Worksheets) sheet.Columns().AdjustToContents(1, 200, 10, 70);
        return Save(wb);
    }
}
