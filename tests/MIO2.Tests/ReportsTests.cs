using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MIO.API.Controllers;
using MIO.Core.DTOs.ReportDTOs;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure.Services;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

[Collection(ApiCollection.Name)]
public class ReportsTests(ApiFixture api)
{
    private static readonly string[] Sections =
        ["overview", "students", "trainers", "groups", "contests", "problems", "submissions", "accounts"];

    private async Task<HttpClient> AdminAsync() => await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

    private static async Task<JsonElement> GetOkAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.True(response.IsSuccessStatusCode, $"{url} -> {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.ReadJsonAsync();
    }

    private static decimal? Kpi(JsonElement report, string key)
    {
        var kpi = report.GetProperty("kpis").EnumerateArray().Single(k => k.GetProperty("key").GetString() == key);
        var value = kpi.GetProperty("value");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetDecimal();
    }

    private static JsonElement Row(JsonElement report, string column, string equals)
    {
        var columns = report.GetProperty("table").GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();
        var index = columns.IndexOf(column);
        return report.GetProperty("table").GetProperty("rows").EnumerateArray()
            .Single(r => r[index].ValueKind != JsonValueKind.Null && r[index].ToString() == equals);
    }

    private static JsonElement Cell(JsonElement report, JsonElement row, string column) =>
        row[report.GetProperty("table").GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList().IndexOf(column)];

    // ---------------------------------------------------------------- authorization

    [Fact]
    public async Task Anonymous_requests_are_unauthorized_for_every_report_and_export()
    {
        var client = api.Data.AnonymousClient();
        foreach (var section in Sections)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/reports/{section}")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"/api/reports/{section}/export", new { format = "csv" })).StatusCode);
        }
    }

    [Theory]
    [InlineData(Role.Student)]
    [InlineData(Role.Trainer)]
    public async Task Non_admins_are_forbidden_for_every_report_and_export(Role role)
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(role));
        foreach (var section in Sections)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/reports/{section}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/reports/{section}/export", new { format = "csv" })).StatusCode);
        }
    }

    [Fact]
    public async Task Admin_can_load_every_section_and_each_section_shows_its_shape()
    {
        var admin = await AdminAsync();
        foreach (var section in Sections)
        {
            var report = await GetOkAsync(admin, $"/api/reports/{section}");
            Assert.Equal(section, report.GetProperty("section").GetString());
            Assert.True(report.GetProperty("kpis").GetArrayLength() > 0);
            Assert.True(report.GetProperty("charts").GetArrayLength() > 0);
        }
    }

    // ---------------------------------------------------------------- validation

    [Theory]
    [InlineData("overview?from=2026-02-01&to=2026-01-01")]
    [InlineData("overview?from=2000-01-01&to=2026-01-01")]
    [InlineData("students?accountStatus=bogus")]
    [InlineData("students?sortBy=passwordHash")]
    [InlineData("students?pageSize=1000")]
    [InlineData("students?page=0")]
    [InlineData("students?sortDir=sideways")]
    [InlineData("groups?groupId=-1")]
    [InlineData("accounts?sortBy=email")]
    public async Task Invalid_filters_are_rejected(string route)
    {
        var response = await (await AdminAsync()).GetAsync("/api/reports/" + route);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_section_is_not_found()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await (await AdminAsync()).GetAsync("/api/reports/secrets")).StatusCode);
    }

    // ---------------------------------------------------------------- metric accuracy

    private sealed record Scenario(TestUser Trainer, TestUser A, TestUser B, TestUser C, TestContest Contest, int GroupId);

    /// <summary>A: graded 80/100 contest + published bank. B: ungraded contest + a bank DRAFT. C: no submissions.</summary>
    private async Task<Scenario> BuildScenarioAsync()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var a = await api.Data.CreateUserAsync(Role.Student);
        var b = await api.Data.CreateUserAsync(Role.Student);
        var c = await api.Data.CreateUserAsync(Role.Student);
        var problem = await api.Data.CreateProblemAsync(trainer, bankProblem: false, points: 100);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1),
            ContestStatus.Running, problem, a, b, c);
        await api.Data.AddContestSubmissionAsync(contest, a, "a", score: 80);
        await api.Data.AddContestSubmissionAsync(contest, b, "b");
        var bank = await api.Data.CreateProblemAsync(trainer, bankProblem: true);
        await api.Data.AddBankSubmissionAsync(bank, a, "bank a");
        await api.Data.AddBankSubmissionAsync(bank, b, "bank b draft", published: false);
        return new Scenario(trainer, a, b, c, contest, contest.GroupId);
    }

    [Fact]
    public async Task Contest_report_uses_the_participant_definition_and_weights_scores()
    {
        var s = await BuildScenarioAsync();
        var report = await GetOkAsync(await AdminAsync(), $"/api/reports/contests?contestId={s.Contest.ContestId}");

        var row = Row(report, "id", s.Contest.ContestId.ToString());
        Assert.Equal(2, Cell(report, row, "participants").GetInt32());
        Assert.Equal(2, Cell(report, row, "submissions").GetInt32());
        Assert.Equal(1, Cell(report, row, "graded").GetInt32());
        Assert.Equal(1, Cell(report, row, "pending").GetInt32());
        Assert.Equal(80, Cell(report, row, "avgScore").GetDecimal());
        Assert.Equal(80, Cell(report, row, "highestScore").GetDecimal());
        Assert.Equal(80, Cell(report, row, "lowestScore").GetDecimal());
        Assert.Equal(80, Cell(report, row, "avgScoreWeighted").GetDecimal());
        Assert.Equal("running", Cell(report, row, "status").GetString());
    }

    [Fact]
    public async Task Overview_counts_only_submitted_work_and_keeps_participation_at_or_below_100()
    {
        var s = await BuildScenarioAsync();
        var report = await GetOkAsync(await AdminAsync(), $"/api/reports/overview?groupId={s.GroupId}");

        Assert.Equal(3, Kpi(report, "totalStudents"));
        Assert.Equal(1, Kpi(report, "totalContests"));
        Assert.Equal(1, Kpi(report, "contestsRunning"));
        Assert.Equal(2, Kpi(report, "contestSubmissions"));
        Assert.Equal(1, Kpi(report, "bankSubmissions"));
        Assert.Equal(3, Kpi(report, "totalSubmissions"));
        Assert.Equal(1, Kpi(report, "gradedSubmissions"));
        Assert.Equal(1, Kpi(report, "pendingGrading"));
        // A and B participated (B only through a contest row; the bank draft does not count); C did not.
        Assert.Equal(66.7m, Kpi(report, "participationRate"));
    }

    [Fact]
    public async Task Students_report_lists_students_without_submissions_and_separates_bank_and_contest()
    {
        var s = await BuildScenarioAsync();
        var admin = await AdminAsync();

        var none = await GetOkAsync(admin, $"/api/reports/students?groupId={s.GroupId}&view=nosubmissions");
        Assert.Equal("nosubmissions", none.GetProperty("view").GetString());
        Assert.Equal(1, none.GetProperty("table").GetProperty("total").GetInt32());
        Assert.Equal(s.C.UserName, Cell(none, none.GetProperty("table").GetProperty("rows")[0], "userName").GetString());

        var all = await GetOkAsync(admin, $"/api/reports/students?groupId={s.GroupId}");
        var a = Row(all, "userName", s.A.UserName);
        Assert.Equal(1, Cell(all, a, "contestSubmissions").GetInt32());
        Assert.Equal(1, Cell(all, a, "bankSubmissions").GetInt32());
        var b = Row(all, "userName", s.B.UserName);
        Assert.Equal(0, Cell(all, b, "bankSubmissions").GetInt32());
    }

    [Fact]
    public async Task Submissions_report_separates_drafts_and_distinguishes_weighted_from_mean_grades()
    {
        var s = await BuildScenarioAsync();
        // A second graded solution on a 200-point problem: weighted 100/300 differs from the mean of 80% and 0%.
        var big = await api.Data.CreateProblemAsync(s.Trainer, bankProblem: false, points: 200);
        await api.WithDbAsync(async db =>
        {
            var contest = await db.Contests.FindAsync(s.Contest.ContestId);
            await db.Entry(contest!).Collection(c => c.Problems).LoadAsync();
            contest!.Problems.Add(await db.Problems.FindAsync(big) ?? throw new InvalidOperationException());
            await db.SaveChangesAsync();
        });
        await api.WithDbAsync(async db =>
        {
            db.ProblemStudents.Add(new ProblemStudent
            {
                ContestId = s.Contest.ContestId, ProblemId = big, StudentId = s.A.StudentId!.Value,
                SubmittedSolutionText = "x", SubmittedAt = api.Factory.Clock.UtcNow, Score = 20, GradedAt = api.Factory.Clock.UtcNow,
            });
            await db.SaveChangesAsync();
        });

        var report = await GetOkAsync(await AdminAsync(), $"/api/reports/submissions?groupId={s.GroupId}");
        Assert.Equal(1, Kpi(report, "bankDrafts") ?? 0);
        Assert.Equal(2, Kpi(report, "gradedSubmissions"));
        Assert.Equal(1, Kpi(report, "pendingGrading"));
        Assert.Equal(66.7m, Kpi(report, "gradingCompletionRate"));
        Assert.Equal(33.3m, Kpi(report, "avgGradeWeighted"));
        Assert.Equal(45m, Kpi(report, "avgGradeMean"));
    }

    [Fact]
    public async Task Cancelled_contests_are_excluded_from_aggregates_and_unavailable_in_the_table()
    {
        var s = await BuildScenarioAsync();
        var cancelledId = await api.WithDbAsync(async db =>
        {
            var contest = new Contest
            {
                Title = "cancelled-" + Guid.NewGuid().ToString("N")[..8], TrainerId = s.Trainer.TrainerId, Status = ContestStatus.Cancelled,
                StartAt = api.Factory.Clock.UtcNow.AddHours(-1), EndAt = api.Factory.Clock.UtcNow.AddHours(1), CancelledAt = api.Factory.Clock.UtcNow,
            };
            db.Contests.Add(contest);
            db.GroupContests.Add(new GroupContest { GroupId = s.GroupId, Contest = contest, AddDate = DateOnly.FromDateTime(api.Factory.Clock.UtcNow) });
            await db.SaveChangesAsync();
            db.ProblemStudents.Add(new ProblemStudent
            {
                ContestId = contest.Id, ProblemId = s.Contest.ProblemId, StudentId = s.C.StudentId!.Value,
                SubmittedSolutionText = "cancelled", SubmittedAt = api.Factory.Clock.UtcNow,
            });
            await db.SaveChangesAsync();
            return contest.Id;
        });

        var admin = await AdminAsync();
        var overview = await GetOkAsync(admin, $"/api/reports/overview?groupId={s.GroupId}");
        Assert.Equal(2, Kpi(overview, "contestSubmissions"));
        Assert.Equal(1, Kpi(overview, "contestsCancelled"));
        Assert.Equal(66.7m, Kpi(overview, "participationRate"));

        var contests = await GetOkAsync(admin, $"/api/reports/contests?groupId={s.GroupId}");
        var row = Row(contests, "id", cancelledId.ToString());
        Assert.Equal(JsonValueKind.Null, Cell(contests, row, "participants").ValueKind);
        Assert.Equal(JsonValueKind.Null, Cell(contests, row, "submissions").ValueKind);
        Assert.Equal("cancelled", Cell(contests, row, "status").GetString());
    }

    [Fact]
    public async Task Archived_groups_are_reported_with_their_status()
    {
        var s = await BuildScenarioAsync();
        await api.WithDbAsync(async db =>
        {
            var group = await db.Groups.FindAsync(s.GroupId);
            group!.IsArchived = true;
            group.ArchivedAt = api.Factory.Clock.UtcNow;
            await db.SaveChangesAsync();
        });

        var report = await GetOkAsync(await AdminAsync(), $"/api/reports/groups?groupId={s.GroupId}");
        Assert.Equal(1, Kpi(report, "archivedGroups"));
        Assert.Equal(0, Kpi(report, "activeGroups"));
        var row = Row(report, "id", s.GroupId.ToString());
        Assert.Equal("archived", Cell(report, row, "status").GetString());
        Assert.Equal(3, Cell(report, row, "students").GetInt32());
        Assert.Equal(66.7m, Cell(report, row, "participationRate").GetDecimal());
        Assert.Equal(80, Cell(report, row, "avgScoreWeighted").GetDecimal());
    }

    [Fact]
    public async Task Trainer_report_describes_owned_contests_and_groups()
    {
        var s = await BuildScenarioAsync();
        var report = await GetOkAsync(await AdminAsync(), $"/api/reports/trainers?trainerId={s.Trainer.TrainerId}");
        var row = Row(report, "id", s.Trainer.TrainerId.ToString()!);
        Assert.Equal(1, Cell(report, row, "groups").GetInt32());
        Assert.Equal(3, Cell(report, row, "students").GetInt32());
        Assert.Equal(1, Cell(report, row, "contests").GetInt32());
        Assert.Equal(1, Cell(report, row, "graded").GetInt32());
        Assert.Equal(1, Cell(report, row, "pending").GetInt32());
    }

    [Fact]
    public async Task Problem_versions_are_separate_rows_that_share_a_family()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var original = await api.Data.CreateProblemAsync(trainer);
        var versionId = await api.Data.CreateProblemAsync(trainer);
        var deletedId = await api.Data.CreateProblemAsync(trainer, deleted: true);
        await api.WithDbAsync(async db =>
        {
            var version = await db.Problems.FindAsync(versionId);
            version!.OriginProblemId = original;
            version.VersionNumber = 2;
            await db.SaveChangesAsync();
        });

        var report = await GetOkAsync(await AdminAsync(), $"/api/reports/problems?trainerId={trainer.TrainerId}");
        Assert.Equal(2, Kpi(report, "totalProblems"));
        Assert.Equal(1, Kpi(report, "problemFamilies"));
        Assert.Equal(2, Cell(report, Row(report, "id", versionId.ToString()), "version").GetInt32());
        Assert.Throws<InvalidOperationException>(() => Row(report, "id", deletedId.ToString()));
        Assert.Equal(2, Kpi(report, "problemsWithoutSubmissions"));
    }

    [Fact]
    public async Task Date_period_uses_utc_day_boundaries()
    {
        var s = await BuildScenarioAsync();
        var admin = await AdminAsync();
        var today = DateOnly.FromDateTime(api.Factory.Clock.UtcNow);
        var yesterday = today.AddDays(-1);

        var inside = await GetOkAsync(admin, $"/api/reports/submissions?groupId={s.GroupId}&from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(3, Kpi(inside, "totalSubmissions"));
        Assert.Equal("day", inside.GetProperty("period").GetProperty("granularity").GetString());

        var outside = await GetOkAsync(admin, $"/api/reports/submissions?groupId={s.GroupId}&from={yesterday:yyyy-MM-dd}&to={yesterday:yyyy-MM-dd}");
        Assert.Equal(0, Kpi(outside, "totalSubmissions"));
        Assert.Null(Kpi(outside, "gradingCompletionRate"));
    }

    [Fact]
    public async Task Empty_datasets_report_unavailable_rates_instead_of_zero_or_errors()
    {
        var admin = await AdminAsync();
        foreach (var section in Sections)
        {
            var report = await GetOkAsync(admin, $"/api/reports/{section}?trainerId=2000000000&groupId=2000000000&contestId=2000000000");
            Assert.True(report.GetProperty("kpis").GetArrayLength() > 0, section);
        }
        var overview = await GetOkAsync(admin, "/api/reports/overview?groupId=2000000000");
        Assert.Null(Kpi(overview, "participationRate"));
        Assert.Equal(0, Kpi(overview, "totalStudents"));
    }

    [Fact]
    public async Task Accounts_report_never_exposes_credentials_or_contact_details()
    {
        await BuildScenarioAsync();
        var response = await (await AdminAsync()).GetAsync("/api/reports/accounts?pageSize=100");
        var text = (await response.Content.ReadAsStringAsync()).ToLowerInvariant();
        Assert.DoesNotContain("password", text);
        Assert.DoesNotContain("@example.test", text);
        Assert.DoesNotContain("token", text);
        Assert.DoesNotContain("phone", text);
    }

    // ---------------------------------------------------------------- export

    private static async Task<string> ReadCsvAsync(HttpResponseMessage response)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }), "CSV must start with a UTF-8 BOM");
        return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
    }

    [Fact]
    public async Task Csv_export_contains_the_full_filtered_dataset_with_localised_headers_and_values()
    {
        var s = await BuildScenarioAsync();
        var admin = await AdminAsync();
        var body = new
        {
            format = "csv",
            filter = new { groupId = s.GroupId, pageSize = 1 },
            columns = new[] { new { key = "fullName", label = "الاسم الكامل" }, new { key = "status", label = "الحالة" } },
            values = new Dictionary<string, string> { ["active"] = "نشط" },
        };
        var response = await admin.PostAsJsonAsync("/api/reports/students/export", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        var csv = await ReadCsvAsync(response);
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("id,الاسم الكامل,userName", lines[0]);
        Assert.Equal(1 + 3, lines.Length);
        Assert.Contains("نشط", lines[1]);
    }

    [Fact]
    public async Task Exports_neutralise_formula_injection_in_csv_and_excel()
    {
        var s = await BuildScenarioAsync();
        const string evil = "=HYPERLINK(\"http://evil.test\",\"x\")";
        await api.WithDbAsync(async db =>
        {
            var group = await db.Groups.FindAsync(s.GroupId);
            group!.Name = evil;
            await db.SaveChangesAsync();
        });
        var admin = await AdminAsync();

        var csv = await ReadCsvAsync(await admin.PostAsJsonAsync("/api/reports/groups/export",
            new { format = "csv", filter = new { groupId = s.GroupId } }));
        Assert.Contains("\"'=HYPERLINK(", csv);
        Assert.DoesNotContain(",=HYPERLINK", csv);

        var xlsx = await admin.PostAsJsonAsync("/api/reports/groups/export",
            new { format = "xlsx", title = "Groups", rtl = true, filter = new { groupId = s.GroupId } });
        Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
        var bytes = await xlsx.Content.ReadAsByteArrayAsync();
        Assert.Equal((byte)'P', bytes[0]);
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        var sheet = workbook.Worksheet(1);
        Assert.True(sheet.RightToLeft);
        var cell = sheet.CellsUsed().Single(c => c.Value.ToString().Contains("HYPERLINK"));
        // The apostrophe is Excel's quote-prefix marker: the cell is stored as inert text, never a formula.
        Assert.Equal(XLDataType.Text, cell.DataType);
        Assert.False(cell.HasFormula);
        Assert.True(cell.Style.IncludeQuotePrefix);
    }

    [Fact]
    public async Task Export_rejects_unknown_formats_and_oversized_requests()
    {
        var admin = await AdminAsync();
        async Task<HttpStatusCode> Post(object body) => (await admin.PostAsJsonAsync("/api/reports/students/export", body)).StatusCode;

        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { format = "docx" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { format = "pdf", filters = Enumerable.Repeat("x", 21) }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { format = "pdf", filters = new[] { new string('x', 301) } }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { format = "pdf", labels = new Dictionary<string, string> { ["ui.page"] = new('x', 201) } }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { format = "csv", title = new string('x', 201) }));
        // Many active filters are fine: each is its own line.
        Assert.Equal(HttpStatusCode.OK, await Post(new { format = "xlsx", filters = Enumerable.Repeat(new string('x', 100), 10) }));
    }

    [Fact]
    public async Task Overview_exports_every_indicator_and_chart_value_shown_on_screen()
    {
        var s = await BuildScenarioAsync();
        var admin = await AdminAsync();
        var screen = await GetOkAsync(admin, $"/api/reports/overview?groupId={s.GroupId}");
        var kpis = screen.GetProperty("kpis").EnumerateArray().ToList();
        var points = screen.GetProperty("charts").EnumerateArray()
            .SelectMany(c => c.GetProperty("series").EnumerateArray()).SelectMany(x => x.GetProperty("points").EnumerateArray()).Count();
        object Body(string format) => new
        {
            format, rtl = true, title = "التقارير", periodLabel = "كل الفترات", filter = new { groupId = s.GroupId },
            filters = new[] { "المجموعة: =cmd" },
            labels = new Dictionary<string, string> { ["kpi.totalStudents"] = "إجمالي الطلاب", ["ui.sheetIndicators"] = "المؤشرات" },
        };

        var csvResponse = await admin.PostAsJsonAsync("/api/reports/overview/export", Body("csv"));
        Assert.Equal(HttpStatusCode.OK, csvResponse.StatusCode);
        var lines = (await ReadCsvAsync(csvResponse)).Split("\r\n").ToList();
        Assert.Contains("Filter,المجموعة: =cmd", lines);
        var first = lines.FindIndex(l => l.StartsWith("Indicator,")) + 1;
        var indicatorLines = lines.Skip(first).TakeWhile(l => l.Length > 0).ToList();
        Assert.Equal(kpis.Count, indicatorLines.Count);
        foreach (var (kpi, line) in kpis.Zip(indicatorLines))
        {
            var value = kpi.GetProperty("value");
            Assert.Equal(value.ValueKind == JsonValueKind.Null ? "Unavailable" : value.GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture),
                line.Split(',')[1]);
        }
        Assert.StartsWith("إجمالي الطلاب,", indicatorLines[kpis.FindIndex(k => k.GetProperty("key").GetString() == "totalStudents")]);
        var chartStart = lines.FindIndex(l => l.StartsWith("Chart,")) + 1;
        Assert.Equal(points, lines.Skip(chartStart).Count(l => l.Length > 0));

        var xlsx = await admin.PostAsJsonAsync("/api/reports/overview/export", Body("xlsx"));
        Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
        using var workbook = new XLWorkbook(new MemoryStream(await xlsx.Content.ReadAsByteArrayAsync()));
        Assert.Equal(["Summary", "المؤشرات", "Chart data"], workbook.Worksheets.Select(w => w.Name));
        Assert.All(workbook.Worksheets, w => Assert.True(w.RightToLeft));
        Assert.Equal(kpis.Count + 1, workbook.Worksheet(2).LastRowUsed()!.RowNumber());
        Assert.Equal(points + 1, workbook.Worksheet(3).LastRowUsed()!.RowNumber());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pdf_export_works_for_every_section_with_a_dated_file_name(bool rtl)
    {
        await BuildScenarioAsync();
        var admin = await AdminAsync();
        foreach (var section in Sections)
        {
            var response = await admin.PostAsJsonAsync($"/api/reports/{section}/export",
                new { format = "pdf", rtl, title = rtl ? "التقارير" : "Reports", periodLabel = "All time" });
            Assert.True(response.IsSuccessStatusCode, $"{section}: {(int)response.StatusCode}");
            Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
            Assert.Matches($@"^report-{section}-\d{{8}}-\d{{4}}\.pdf$", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        }
    }

    [Fact]
    public void Pdf_layout_survives_awkward_data()
    {
        var longWord = new string('W', 400);
        var rows = new List<List<object?>>
        {
            new() { 1, longWord, "مرحبا " + longWord, "🎓 漢字", null, 0 },
            new() { 2, "", "=1+1", "a,b\nc", DateTime.UnixEpoch, long.MaxValue },
        };
        var categories = Enumerable.Range(0, 80).Select(i => new PointDto($"category {i} {longWord[..60]}", i)).ToList();
        var days = Enumerable.Range(0, 400).Select(i => new PointDto(new DateOnly(2025, 1, 1).AddDays(i).ToString("yyyy-MM-dd"), 0.5m * i)).ToList();
        var report = new ReportDto("students", "directory", new ReportPeriodDto(null, null, "day"), DateTime.UnixEpoch,
            Enumerable.Range(0, 23).Select(i => new KpiDto("k" + i, i % 3 == 0 ? null : i, "count", "snapshot")).ToList(),
            [new("byCity", "bar", "count", [new("byCity", categories)]), new("one", "line", "count", [new("one", [new("2026-01", 1)])]),
             new("trend", "line", "count", [new("trend", days)]), new("empty", "donut", "count", [new("empty", [])])],
            new TableDto(["id", "fullName", "school", "city", "createdAt", "lifetimePoints"], rows, rows.Count, 1, rows.Count));

        foreach (var rtl in new[] { false, true })
        {
            var file = ReportExporter.Build(report, new ReportExportRequest { Format = "pdf", Rtl = rtl, Title = longWord[..200] }, DateTime.UnixEpoch);
            Assert.Equal("%PDF", Encoding.ASCII.GetString(file.Content, 0, 4));
        }
    }

    [Fact]
    public async Task Pdf_refuses_more_rows_than_its_limit_instead_of_truncating()
    {
        const string marker = "pdflimit";
        var day = new DateTime(2001, 3, 4, 12, 0, 0, DateTimeKind.Utc);
        await api.WithDbAsync(async db =>
        {
            db.Users.AddRange(Enumerable.Range(0, ReportExporter.PdfRowLimit + 1).Select(i => new User
            {
                FirstName = "Bulk", LastName = i.ToString(), UserName = marker + i, Email = $"{marker}{i}@example.test",
                PasswordHash = [1], PasswordSalt = [1], ProfileImageUrl = "", PhoneNumber = "+9706" + i.ToString("00000000"),
                IsActive = false, CreatedAt = day, LastUpdatedAt = day, RoleID = Role.Student,
            }));
            await db.SaveChangesAsync();
        });
        try
        {
            var admin = await AdminAsync();
            var filter = new { from = "2001-03-04", to = "2001-03-04" };

            var pdf = await admin.PostAsJsonAsync("/api/reports/accounts/export", new { format = "pdf", filter });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, pdf.StatusCode);
            Assert.Equal("PDF_TOO_LARGE", (await pdf.ReadJsonAsync()).GetProperty("code").GetString());

            var csv = await admin.PostAsJsonAsync("/api/reports/accounts/export", new { format = "csv", filter });
            Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
            Assert.Equal(1 + ReportExporter.PdfRowLimit + 1, (await ReadCsvAsync(csv)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        }
        finally
        {
            await api.WithDbAsync(db => db.Users.Where(u => u.UserName.StartsWith(marker)).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Download_file_name_is_readable_by_the_allowed_frontend_origin_only()
    {
        var admin = await AdminAsync();
        async Task<HttpResponseMessage> Export(string origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/reports/groups/export") { Content = JsonContent.Create(new { format = "csv" }) };
            request.Headers.Add("Origin", origin);
            return await admin.SendAsync(request);
        }

        var allowed = await Export("http://localhost:5173");
        Assert.True(allowed.Headers.TryGetValues("Access-Control-Expose-Headers", out var exposed));
        Assert.Contains("Content-Disposition", string.Join(',', exposed!));

        var foreign = await Export("https://evil.example.invalid");
        Assert.False(foreign.Headers.Contains("Access-Control-Allow-Origin"));
    }

    // ---------------------------------------------------------------- client aborts

    private static ExceptionContext ExceptionContextFor(bool clientAborted)
    {
        using var cts = new CancellationTokenSource();
        if (clientAborted) cts.Cancel();
        var http = new DefaultHttpContext { RequestAborted = cts.Token };
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return new ExceptionContext(action, new List<IFilterMetadata>()) { Exception = new InvalidOperationException("Operation cancelled by user") };
    }

    [Fact]
    public void Aborted_report_request_is_answered_quietly_not_as_a_server_error()
    {
        var context = ExceptionContextFor(clientAborted: true);
        new ClientAbortedRequestAttribute().OnException(context);
        Assert.True(context.ExceptionHandled);
        Assert.Equal(499, Assert.IsType<StatusCodeResult>(context.Result).StatusCode);
    }

    [Fact]
    public void A_real_failure_with_the_client_still_connected_is_not_swallowed()
    {
        var context = ExceptionContextFor(clientAborted: false);
        new ClientAbortedRequestAttribute().OnException(context);
        Assert.False(context.ExceptionHandled);
        Assert.Null(context.Result);
    }
}
