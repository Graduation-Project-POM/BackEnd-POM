using System.Globalization;
using System.Text;
using MIO.Core.DTOs.ReportDTOs;
using QuestPDF.Drawing;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace MIO.Infrastructure.Services;

/// <summary>
/// Draws a report as a vector PDF (A4 landscape): selectable text, charts drawn from the same figures the screen
/// shows, repeated table headers and page numbers. All display text comes from the request's localised labels.
///
/// Licensing: QuestPDF is used under its Community licence (v3.0, 6 July 2026), which covers this university
/// graduation project. It is NOT transferable and public-sector bodies are not eligible: whoever runs the platform
/// in production must qualify in their own right or buy a licence (docs: https://www.questpdf.com/license/).
/// Fonts: Almarai (SIL OFL 1.1, Assets/Fonts; chosen because its text extracts and searches cleanly) and the Lato that ships with QuestPDF. No system fonts.
/// </summary>
public static class ReportPdf
{
    private const string Brand = "#8b1d23";
    private const string Ink = "#1e293b";
    private const string Muted = "#64748b";
    private const string Line = "#e2e8f0";
    private const string Soft = "#f8fafc";

    private const float PageMargin = 28;
    private const float ContentWidth = 842 - 2 * PageMargin;

    private static readonly string[] SeriesColors = ["#8b1d23", "#4f46e5", "#059669", "#d97706", "#64748b"];

    private static readonly Dictionary<string, string> KeyColors = new()
    {
        ["active"] = "#059669", ["graded"] = "#059669", ["verified"] = "#059669", ["easy"] = "#059669",
        ["inactive"] = "#94a3b8", ["archived"] = "#94a3b8", ["ended"] = "#94a3b8", ["exempt"] = "#94a3b8",
        ["unverified"] = "#d97706", ["pending"] = "#d97706", ["upcoming"] = "#d97706", ["medium"] = "#d97706",
        ["running"] = "#4f46e5", ["bank"] = "#4f46e5", ["student"] = "#4f46e5",
        ["cancelled"] = "#dc2626", ["hard"] = "#dc2626", ["contest"] = "#8b1d23", ["trainer"] = "#8b1d23", ["admin"] = "#475569",
    };

    private static readonly byte[] Logo;

    static ReportPdf()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.UseSystemFonts = false;
        // User-entered text may contain characters no bundled font has (emoji, other scripts): draw what we can.
        QuestPDF.Settings.ThrowOnMissingTextGlyphs = false;
        foreach (var name in new[] { "Almarai-Regular.ttf", "Almarai-Bold.ttf" })
        {
            using var font = Resource(name);
            FontManager.RegisterFontFromStream(font);
        }
        using var logo = Resource("logoPOM.png");
        using var copy = new MemoryStream();
        logo.CopyTo(copy);
        Logo = copy.ToArray();
    }

    private static Stream Resource(string fileName)
    {
        var assembly = typeof(ReportPdf).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(fileName, StringComparison.Ordinal));
        return assembly.GetManifestResourceStream(name)!;
    }

    public static byte[] Render(ReportDto report, ReportExportRequest request)
    {
        var text = new ReportLabels(request);
        var rtl = request.Rtl;

        return Document.Create(document => document.Page(page =>
        {
            page.Size(PageSizes.A4.Landscape());
            page.Margin(PageMargin);
            if (rtl) page.ContentFromRightToLeft();
            page.DefaultTextStyle(style =>
            {
                style = style.FontFamily(rtl ? ["Almarai", "Lato"] : ["Lato", "Almarai"]).FontSize(9).FontColor(Ink);
                return rtl ? style.DirectionFromRightToLeft() : style.DirectionFromLeftToRight();
            });

            page.Header().PaddingBottom(8).Element(c => Header(c, report, request, text));
            page.Content().Column(column =>
            {
                column.Spacing(10);
                column.Item().Element(c => Scope(c, request, text));
                if (report.Kpis.Count > 0) column.Item().Element(c => Indicators(c, report.Kpis, text));
                Charts(column, report.Charts, text);
                if (report.Table != null) column.Item().Element(c => DataTable(c, report.Table, text));
            });
            page.Footer().PaddingTop(6).AlignCenter().Text(t =>
            {
                t.DefaultTextStyle(s => s.FontSize(8).FontColor(Muted));
                t.Span(text.Ui("page", "Page") + " ");
                t.CurrentPageNumber();
                t.Span(" / ");
                t.TotalPages();
            });
        })).GeneratePdf();
    }

    // ------------------------------------------------------------------ page furniture

    private static void Header(IContainer container, ReportDto report, ReportExportRequest request, ReportLabels text) =>
        container.BorderBottom(1.5f).BorderColor(Brand).PaddingBottom(6).Row(row =>
        {
            row.ConstantItem(46).Height(36).Image(Logo).FitArea();
            row.ConstantItem(8);
            row.RelativeItem().AlignMiddle().Column(c =>
            {
                c.Item().Text(text.Ui("platformName", "Palestine Mathematics Olympiad")).FontSize(8).FontColor(Muted);
                c.Item().Text(request.Title ?? report.Section).FontSize(14).Bold().FontColor(Brand);
            });
            row.AutoItem().AlignMiddle().Column(c =>
            {
                c.Item().Text(text.Ui("generatedAt", "Generated (UTC)")).FontSize(8).FontColor(Muted);
                c.Item().Text(report.GeneratedAtUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).FontSize(9);
            });
        });

    private static void Scope(IContainer container, ReportExportRequest request, ReportLabels text) =>
        container.Background(Soft).Border(0.5f).BorderColor(Line).Padding(8).Column(c =>
        {
            c.Spacing(2);
            c.Item().Text($"{text.Ui("period", "Reporting period")}: {request.PeriodLabel}");
            c.Item().Text($"{text.Ui("filters", "Filters")}: " +
                          (request.Filters.Count == 0 ? text.Ui("noFilters", "None") : string.Join("  |  ", request.Filters)));
        });

    private static void Indicators(IContainer container, List<KpiDto> kpis, ReportLabels text) =>
        container.Column(column =>
        {
            const int perRow = 5;
            column.Spacing(6);
            foreach (var chunk in kpis.Chunk(perRow))
            {
                column.Item().ShowEntire().Row(row =>
                {
                    row.Spacing(6);
                    foreach (var kpi in chunk)
                        row.RelativeItem().Border(0.5f).BorderColor(Line).Padding(6).Column(c =>
                        {
                            c.Item().Text(text.Kpi(kpi.Key)).FontSize(8).FontColor(Muted);
                            c.Item().Text(text.KpiValue(kpi)).FontSize(15).Bold();
                            c.Item().Text(text.Basis(kpi.Basis)).FontSize(7).FontColor(kpi.Basis == "period" ? Brand : Muted);
                        });
                    for (var i = chunk.Length; i < perRow; i++) row.RelativeItem();
                });
            }
        });

    // ------------------------------------------------------------------ charts

    private static void Charts(ColumnDescriptor column, List<ChartDto> charts, ReportLabels text)
    {
        var half = new List<ChartDto>();

        void Flush()
        {
            if (half.Count == 0) return;
            var pair = half.ToArray();
            half.Clear();
            var item = column.Item();
            if (pair.All(Fits)) item = item.ShowEntire();
            item.Row(row =>
            {
                row.Spacing(10);
                foreach (var chart in pair) row.RelativeItem().Element(c => Card(c, chart, (ContentWidth - 10) / 2, text));
                if (pair.Length == 1) row.RelativeItem();
            });
        }

        foreach (var chart in charts)
        {
            if (chart.Type == "line")
            {
                Flush();
                column.Item().ShowEntire().Element(c => Card(c, chart, ContentWidth, text));
                continue;
            }
            half.Add(chart);
            if (half.Count == 2) Flush();
        }
        Flush();
    }

    /// <summary>A card with very many categories may be taller than a page, so it must be allowed to break.</summary>
    private static bool Fits(ChartDto chart) =>
        chart.Type != "bar" || (chart.Series.FirstOrDefault()?.Points.Count ?? 0) * chart.Series.Count <= 30;

    private static void Card(IContainer container, ChartDto chart, float width, ReportLabels text) =>
        container.Border(0.5f).BorderColor(Line).Padding(8).Column(c =>
        {
            c.Spacing(6);
            c.Item().Text(text.ChartTitle(chart.Key)).FontSize(10).Bold();
            var empty = chart.Series.All(s => s.Points.All(p => (p.Value ?? 0) == 0));
            if (empty) c.Item().PaddingVertical(24).AlignCenter().Text(text.Ui("noChartData", "No data for the selected filters")).FontColor(Muted);
            else if (chart.Type == "donut") c.Item().Element(x => Donut(x, chart, text));
            else if (chart.Type == "line") c.Item().Element(x => Trend(x, chart, width - 16, text));
            else c.Item().Element(x => Bars(x, chart, text));
        });

    private static void Legend(IContainer container, ChartDto chart, ReportLabels text) =>
        container.AlignCenter().Row(row =>
        {
            row.Spacing(14);
            for (var i = 0; i < chart.Series.Count; i++)
            {
                var index = i;
                row.AutoItem().Row(item =>
                {
                    item.Spacing(4);
                    item.ConstantItem(8).AlignMiddle().Height(8).Background(SeriesColors[index % SeriesColors.Length]);
                    item.AutoItem().Text(text.Series(chart.Series[index].Key)).FontSize(8);
                });
            }
        });

    private static void Bars(IContainer container, ChartDto chart, ReportLabels text) =>
        container.Column(c =>
        {
            c.Spacing(3);
            var keys = chart.Series[0].Points.Select(p => p.Key).ToList();
            var max = chart.Unit == "percent" ? 100m : Math.Max(1m, chart.Series.SelectMany(s => s.Points).Max(p => p.Value ?? 0));
            for (var i = 0; i < keys.Count; i++)
            {
                var index = i;
                c.Item().ShowEntire().Row(row =>
                {
                    row.Spacing(5);
                    row.RelativeItem(2).AlignMiddle().Text(text.Category(keys[index], chart.Key)).FontSize(8);
                    row.RelativeItem(3).AlignMiddle().Column(bars =>
                    {
                        bars.Spacing(1);
                        for (var s = 0; s < chart.Series.Count; s++)
                        {
                            var value = index < chart.Series[s].Points.Count ? chart.Series[s].Points[index].Value : null;
                            var share = (float)Math.Clamp((value ?? 0) / max, 0, 1);
                            var color = SeriesColors[s % SeriesColors.Length];
                            bars.Item().Height(chart.Series.Count > 1 ? 6 : 9).Row(bar =>
                            {
                                if (share > 0) bar.RelativeItem(share).Background(color);
                                if (share < 1) bar.RelativeItem(1 - share);
                            });
                        }
                    });
                    row.ConstantItem(chart.Series.Count > 1 ? 56 : 36).AlignMiddle().Text(string.Join(" / ",
                        chart.Series.Select(s => text.Number(index < s.Points.Count ? s.Points[index].Value : null, chart.Unit)))).FontSize(8);
                });
            }
            if (chart.Series.Count > 1) c.Item().PaddingTop(4).Element(x => Legend(x, chart, text));
        });

    private static void Donut(IContainer container, ChartDto chart, ReportLabels text)
    {
        var points = chart.Series[0].Points;
        var total = points.Sum(p => p.Value ?? 0);

        var svg = new StringBuilder("<svg xmlns='http://www.w3.org/2000/svg' width='120' height='120' viewBox='0 0 120 120'>");
        var start = -Math.PI / 2;
        for (var i = 0; i < points.Count; i++)
        {
            var value = points[i].Value ?? 0;
            if (value <= 0 || total <= 0) continue;
            var color = Color(points[i].Key, i);
            var sweep = (double)(value / total) * 2 * Math.PI;
            if (sweep >= 2 * Math.PI - 1e-6)
                svg.Append(CultureInfo.InvariantCulture, $"<circle cx='60' cy='60' r='47' fill='none' stroke='{color}' stroke-width='18'/>");
            else
            {
                double x1 = 60 + 47 * Math.Cos(start), y1 = 60 + 47 * Math.Sin(start);
                double x2 = 60 + 47 * Math.Cos(start + sweep), y2 = 60 + 47 * Math.Sin(start + sweep);
                svg.Append(CultureInfo.InvariantCulture,
                    $"<path d='M {x1:0.###} {y1:0.###} A 47 47 0 {(sweep > Math.PI ? 1 : 0)} 1 {x2:0.###} {y2:0.###}' fill='none' stroke='{color}' stroke-width='18'/>");
            }
            start += sweep;
        }
        svg.Append("</svg>");

        container.Row(row =>
        {
            row.Spacing(12);
            row.ConstantItem(100).AlignMiddle().Height(100).Layers(layers =>
            {
                layers.PrimaryLayer().Svg(svg.ToString());
                layers.Layer().AlignCenter().AlignMiddle().Column(c =>
                {
                    c.Item().AlignCenter().Text(text.Number(total, "count")).FontSize(13).Bold();
                    c.Item().AlignCenter().Text(text.Ui("total", "Total")).FontSize(7).FontColor(Muted);
                });
            });
            row.RelativeItem().AlignMiddle().Column(c =>
            {
                c.Spacing(3);
                for (var i = 0; i < points.Count; i++)
                {
                    var point = points[i];
                    var color = Color(point.Key, i);
                    c.Item().Row(item =>
                    {
                        item.Spacing(6);
                        item.ConstantItem(8).AlignMiddle().Height(8).Background(color);
                        item.RelativeItem().Text(text.Category(point.Key, chart.Key));
                        item.ConstantItem(46).Text(text.Number(point.Value, "count")).Bold();
                        item.ConstantItem(40).Text(total > 0 ? text.Number(100 * (point.Value ?? 0) / total, "percent") : "—").FontColor(Muted);
                    });
                }
            });
        });
    }

    /// <summary>Line chart. The SVG holds only shapes; every label is real text so Arabic is shaped and searchable.</summary>
    private static void Trend(IContainer container, ChartDto chart, float width, ReportLabels text)
    {
        // inset: half a date label, so the first and last labels can sit centred under their points.
        const float axis = 40, height = 110, inset = 22;
        var plot = width - axis;
        var keys = chart.Series[0].Points.Select(p => p.Key).ToList();
        var max = NiceMax(chart.Series.SelectMany(s => s.Points).Max(p => p.Value ?? 0));
        float X(int i)
        {
            var x = keys.Count == 1 ? plot / 2 : inset + i * (plot - 2 * inset) / (keys.Count - 1);
            return text.Rtl ? plot - x : x;   // time runs right-to-left in Arabic, as on screen
        }
        float Y(decimal v) => 4 + (height - 8) * (1 - (float)(v / max));

        var svg = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
            $"<svg xmlns='http://www.w3.org/2000/svg' width='{plot}' height='{height}' viewBox='0 0 {plot} {height}'>"));
        for (var g = 0; g <= 4; g++)
            svg.Append(CultureInfo.InvariantCulture, $"<line x1='0' x2='{plot}' y1='{Y(max * g / 4)}' y2='{Y(max * g / 4)}' stroke='#e2e8f0' stroke-width='0.6'/>");
        for (var s = 0; s < chart.Series.Count; s++)
        {
            var color = SeriesColors[s % SeriesColors.Length];
            var values = chart.Series[s].Points;
            var line = string.Join(' ', values.Select((p, i) => string.Create(CultureInfo.InvariantCulture, $"{X(i):0.##},{Y(p.Value ?? 0):0.##}")));
            if (values.Count > 1) svg.Append($"<polyline points='{line}' fill='none' stroke='{color}' stroke-width='1.4'/>");
            if (values.Count <= 31)
                for (var i = 0; i < values.Count; i++)
                    svg.Append(CultureInfo.InvariantCulture, $"<circle cx='{X(i):0.##}' cy='{Y(values[i].Value ?? 0):0.##}' r='1.8' fill='{color}'/>");
        }
        svg.Append("</svg>");

        // At most ten date labels, each centred under its own point and no wider than the gap, so they never collide.
        var every = Math.Max(1, (int)Math.Ceiling(keys.Count / 10.0));
        var labelled = Enumerable.Range(0, keys.Count).Where(i => i % every == 0).OrderBy(X).ToList();
        var labelWidth = keys.Count == 1 ? 2 * inset : Math.Min(2 * inset, every * (plot - 2 * inset) / (keys.Count - 1));

        container.Column(c =>
        {
            c.Item().Row(row =>
            {
                row.ConstantItem(axis).Height(height + 16).Column(labels =>
                {
                    for (var g = 4; g >= 0; g--)
                    {
                        // The last label takes whatever height its font needs (Arabic line boxes are taller).
                        var slot = g == 0 ? labels.Item() : labels.Item().Height((height - 8) / 4f);
                        slot.Text(text.Number(Math.Round(max * g / 4, 1), "count")).FontSize(7).FontColor(Muted);
                    }
                });
                row.ConstantItem(plot).Height(height).Svg(svg.ToString());
            });
            // Positions are computed left to right (X already mirrors for Arabic); each label keeps its own text direction.
            c.Item().ContentFromLeftToRight().Row(row =>
            {
                var cursor = 0f;
                var origin = text.Rtl ? 0 : axis;   // the value axis is on the right in Arabic
                foreach (var i in labelled)
                {
                    var left = origin + X(i) - labelWidth / 2;
                    row.ConstantItem(Math.Max(0, left - cursor));
                    var cell = row.ConstantItem(labelWidth);
                    (text.Rtl ? cell.ContentFromRightToLeft() : cell).AlignCenter().Text(text.Category(keys[i], chart.Key)).FontSize(7).FontColor(Muted);
                    cursor = Math.Max(cursor, left) + labelWidth;
                }
            });
            if (chart.Series.Count > 1) c.Item().PaddingTop(4).Element(x => Legend(x, chart, text));
        });
    }

    private static decimal NiceMax(decimal value)
    {
        if (value <= 4) return 4;
        var step = 1m;
        while (step * 40 < value) step *= 10;
        return Math.Ceiling(value / (4 * step)) * 4 * step;
    }

    private static string Color(string key, int index) => KeyColors.TryGetValue(key, out var c) ? c : SeriesColors[index % SeriesColors.Length];

    // ------------------------------------------------------------------ table

    private static void DataTable(IContainer container, TableDto table, ReportLabels text)
    {
        var columns = table.Columns.Select((key, index) => (key, index)).Where(c => c.key != "id").ToList();
        var headers = columns.Select(c => text.Column(c.key)).ToList();
        var rows = table.Rows.Select(r => columns.Select(c => text.Cell(r[c.index], c.key)).ToList()).ToList();
        var (widths, fontSize) = Widths(headers, rows);

        container.Column(column =>
        {
            column.Spacing(4);
            column.Item().EnsureSpace(60).Text($"{text.Ui("rows", "Rows")}: {table.Total.ToString("#,##0", CultureInfo.InvariantCulture)}").FontSize(8).FontColor(Muted);
            if (rows.Count == 0)
            {
                column.Item().PaddingVertical(16).AlignCenter().Text(text.Ui("noRows", "Nothing matches the current filters.")).FontColor(Muted);
                return;
            }
            column.Item().Table(t =>
            {
                t.ColumnsDefinition(d => { foreach (var w in widths) d.RelativeColumn(w); });
                t.Header(header =>
                {
                    foreach (var h in headers)
                        header.Cell().Background("#f1f5f9").BorderBottom(0.8f).BorderColor(Brand).Padding(3).Text(h).FontSize(fontSize).Bold();
                });
                for (var r = 0; r < rows.Count; r++)
                    foreach (var value in rows[r])
                        t.Cell().ShowEntire().Background(r % 2 == 1 ? Soft : "#ffffff").BorderBottom(0.4f).BorderColor(Line).Padding(3)
                            .Text(value).FontSize(fontSize);
            });
        });
    }

    /// <summary>
    /// Column widths that keep words whole: every column gets at least the width of its longest word, and the font
    /// shrinks (never below 5.5 pt) until those minimums fit the page.
    /// </summary>
    private static (float[] Widths, float FontSize) Widths(List<string> headers, List<List<string>> rows)
    {
        const float padding = 8, glyph = 0.58f, boldGlyph = 0.66f;
        static int Longest(string v) => v.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Length).DefaultIfEmpty(1).Max();
        var longest = new float[headers.Count];   // in body-glyph units
        var typical = new float[headers.Count];
        for (var c = 0; c < headers.Count; c++)
        {
            var cells = rows.Select(r => r[c]).ToList();
            var body = cells.Count == 0 ? 1 : cells.Max(Longest);
            longest[c] = Math.Max(3, Math.Min(30, Math.Max(body, Longest(headers[c]) * boldGlyph / glyph)));
            typical[c] = Math.Min(32, (float)cells.Append(headers[c]).Average(v => v.Length));
        }

        var fontSize = 8.5f;
        float[] Minimums() => longest.Select(n => n * glyph * fontSize + padding).ToArray();
        while (fontSize > 5.5f && Minimums().Sum() > ContentWidth) fontSize -= 0.25f;

        var minimum = Minimums();
        var spare = Math.Max(0, ContentWidth - minimum.Sum());
        var want = typical.Select((n, c) => Math.Max(0.5f, n * glyph * fontSize + padding - minimum[c])).ToArray();
        return (minimum.Select((m, c) => m + spare * want[c] / want.Sum()).ToArray(), fontSize);
    }
}
