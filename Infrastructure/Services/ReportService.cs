using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MIO.Core.DTOs.ReportDTOs;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO.Core.Settings;
using MIO2.Core.Entities;

namespace MIO.Infrastructure.Services;

/// <summary>
/// Read-only admin reports computed from the live database with server-side aggregation.
///
/// Metric definitions (also documented for admins in the UI):
///  * Submitted work: published bank submissions and published contest submissions. Drafts are reported separately and
///    never count as submitted, graded or pending.
///  * Contest participant: a distinct student with at least one ProblemStudent row in the contest (the existing
///    ContestParticipants definition). Cancelled and deleted contests are excluded from every aggregate.
///  * Graded: a published contest submission with a score. Pending grading: published, no score.
///    Bank submissions are never graded, so grading metrics cover contest submissions only.
///  * Grading completion rate = graded / (graded + pending), over submissions in the period (by SubmittedAt).
///  * Weighted grade % = sum(score) / sum(problem points) over graded submissions. Mean grade % is the arithmetic
///    mean of each graded submission's score / points. They differ when problems carry different points.
///  * Participation rate = eligible students (accepted and active) with at least one qualifying submission in the
///    period / eligible students. Numerator is a subset of the denominator, so it cannot exceed 100%.
///  * Lifetime points, lifetime solved and rank are stored cumulative values (StudentStatistics) and are NOT
///    date-filtered; period figures are labelled separately.
///  * Trainer figures describe contests and groups assigned to the trainer. They are not grading activity performed by
///    that trainer (the data does not record who graded).
/// </summary>
public sealed partial class ReportService(AppDbContext db, TimeProvider time, StudentStatistics stats) : IReportService
{
    public const int ExportLimit = 50_000;
    private const int MaxPageSize = 100;
    private const int ChartTop = 10;

    private const int OptionCap = 500;

    public async Task<ReportFilterOptionsDto> GetFilterOptionsAsync(CancellationToken ct)
    {
        var students = db.Students.AsNoTracking();
        return new ReportFilterOptionsDto(
            await students.Select(s => s.City).Distinct().OrderBy(x => x).Take(OptionCap).ToListAsync(ct),
            await students.Select(s => s.SchoolName).Distinct().OrderBy(x => x).Take(OptionCap).ToListAsync(ct),
            await students.Select(s => s.GradeLevel).Distinct().OrderBy(x => x).Take(OptionCap).ToListAsync(ct),
            await db.Problems.AsNoTracking().Where(p => !p.IsDeleted).Select(p => p.Topic).Distinct().OrderBy(x => x).Take(OptionCap).ToListAsync(ct),
            (await db.Groups.AsNoTracking().OrderBy(g => g.Name).Take(OptionCap).Select(g => new { g.Id, g.Name }).ToListAsync(ct))
                .Select(g => new OptionDto(g.Id, g.Name)).ToList(),
            (await db.Trainers.AsNoTracking().OrderBy(t => t.User.FirstName).ThenBy(t => t.User.LastName).Take(OptionCap)
                .Select(t => new { t.Id, t.User.FirstName, t.User.LastName }).ToListAsync(ct))
                .Select(t => new OptionDto(t.Id, FullName(t.FirstName, t.LastName))).ToList(),
            (await db.Contests.AsNoTracking().Where(c => !c.IsDeleted).OrderByDescending(c => c.StartAt).Take(OptionCap)
                .Select(c => new { c.Id, c.Title }).ToListAsync(ct))
                .Select(c => new OptionDto(c.Id, c.Title)).ToList());
    }

    public Task<ReportDto> GetAsync(string section, ReportFilter filter, CancellationToken ct) =>
        BuildAsync(section, filter, forExport: false, ct, ExportLimit);

    public Task<ReportDto> GetForExportAsync(string section, ReportFilter filter, int maxRows, CancellationToken ct) =>
        BuildAsync(section, filter, forExport: true, ct, Math.Min(maxRows, ExportLimit));

    private async Task<ReportDto> BuildAsync(string section, ReportFilter filter, bool forExport, CancellationToken ct, int maxRows)
    {
        section = (section ?? "").ToLowerInvariant();
        if (!IReportService.Sections.Contains(section))
            throw new AppException("UNKNOWN_REPORT", "Unknown report section.", StatusCodes.Status404NotFound);

        if (forExport) { filter.Page = 1; filter.PageSize = 1; }
        else if (filter.Page < 1 || filter.PageSize < 1 || filter.PageSize > MaxPageSize)
            throw new AppException("INVALID_PAGING", $"page must be >= 1 and pageSize between 1 and {MaxPageSize}.",
                StatusCodes.Status400BadRequest);

        var now = time.GetUtcNow().UtcDateTime;
        var sc = new ReportScope(db, filter, now);
        var paging = new Paging(sc.F.Page, sc.F.PageSize, forExport, maxRows);

        var (view, kpis, charts, table) = section switch
        {
            "overview" => await OverviewAsync(sc, ct),
            "students" => await StudentsAsync(sc, paging, ct),
            "trainers" => await TrainersAsync(sc, paging, ct),
            "groups" => await GroupsAsync(sc, paging, ct),
            "contests" => await ContestsAsync(sc, paging, ct),
            "problems" => await ProblemsAsync(sc, paging, ct),
            "submissions" => await SubmissionsAsync(sc, paging, ct),
            _ => await AccountsAsync(sc, paging, ct),
        };

        return new ReportDto(section, view, sc.Period, now, kpis, charts, table);
    }

    private sealed record Paging(int Page, int PageSize, bool All, int MaxRows)
    {
        public int Skip => All ? 0 : (Page - 1) * PageSize;
        public int Take => All ? MaxRows : PageSize;
    }

    // ================================================================== helpers

    private static KpiDto K(string key, long value, string basis = "snapshot") => new(key, value, "count", basis);
    private static KpiDto Pct(string key, decimal? value, string basis = "period") => new(key, value, "percent", basis);

    /// <summary>numerator/denominator as a percentage; null (unavailable) when the denominator is empty; never above 100.</summary>
    private static decimal? Rate(long numerator, long denominator) =>
        denominator <= 0 ? null : Math.Round(100m * Math.Min(numerator, denominator) / denominator, 1, MidpointRounding.AwayFromZero);

    private static decimal? Weighted(long earned, long max) =>
        max <= 0 ? null : Math.Round(100m * earned / max, 1, MidpointRounding.AwayFromZero);

    private static ChartDto Cat(string key, string type, IEnumerable<(string Key, long Value)> points, string unit = "count") =>
        new(key, type, unit, [new SeriesDto(key, points.Select(p => new PointDto(p.Key, p.Value)).ToList())]);

    private static void SortCheck(ReportScope sc, string[] allowed)
    {
        if (sc.F.SortBy != null && !allowed.Contains(sc.F.SortBy, StringComparer.OrdinalIgnoreCase))
            throw new AppException("INVALID_SORT", "Unsupported sortBy for this report.", StatusCodes.Status400BadRequest);
    }

    private static bool Desc(ReportScope sc, bool defaultDesc) =>
        sc.F.SortDir == null ? defaultDesc : sc.F.SortDir == "desc";

    private static TableDto PageRows(List<string> columns, List<List<object?>> rows, Paging p)
    {
        var total = rows.Count;
        if (p.All && total > p.MaxRows) throw TooLarge(p);
        var page = p.All ? rows : rows.Skip(p.Skip).Take(p.Take).ToList();
        return new TableDto(columns, page, total, p.All ? 1 : p.Page, p.All ? Math.Max(total, 1) : p.PageSize);
    }

    /// <summary>The export is refused outright: a file is never silently cut short.</summary>
    private static AppException TooLarge(Paging p) =>
        new(p.MaxRows < ExportLimit ? "PDF_TOO_LARGE" : "EXPORT_TOO_LARGE",
            $"The report has more than {p.MaxRows} rows; narrow the filters.", StatusCodes.Status422UnprocessableEntity);

    private sealed record DayCount(DateTime Day, int N);

    private static async Task<List<DayCount>> DaysAsync(IQueryable<DateTime> dates, CancellationToken ct) =>
        (await dates.GroupBy(d => d.Date).Select(g => new { Day = g.Key, N = g.Count() }).ToListAsync(ct))
        .Select(x => new DayCount(x.Day, x.N)).ToList();

    /// <summary>Several series over a common, zero-filled day or month axis.</summary>
    private static ChartDto Trend(ReportScope sc, string key, params (string Name, List<DayCount> Days)[] series)
    {
        var monthly = sc.Granularity == "month";
        string Bucket(DateTime d) => monthly ? d.ToString("yyyy-MM", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var all = series.SelectMany(s => s.Days).Select(d => d.Day).ToList();
        DateTime? first = sc.FromUtc ?? (all.Count > 0 ? all.Min() : null);
        DateTime? last = sc.FromUtc != null ? (sc.ToUtcExclusive?.AddDays(-1) ?? sc.Now.Date) : (all.Count > 0 ? all.Max() : null);
        if (sc.ToUtcExclusive != null && sc.FromUtc == null && all.Count > 0) last = sc.ToUtcExclusive.Value.AddDays(-1);

        var keys = new List<string>();
        if (first != null && last != null && first <= last)
        {
            var cursor = monthly ? new DateTime(first.Value.Year, first.Value.Month, 1) : first.Value.Date;
            var end = last.Value.Date;
            while (cursor <= end && keys.Count < 4000)
            {
                keys.Add(Bucket(cursor));
                cursor = monthly ? cursor.AddMonths(1) : cursor.AddDays(1);
            }
        }

        var result = series.Select(s =>
        {
            var byKey = s.Days.GroupBy(d => Bucket(d.Day)).ToDictionary(g => g.Key, g => g.Sum(x => x.N));
            return new SeriesDto(s.Name, keys.Select(k => new PointDto(k, byKey.GetValueOrDefault(k))).ToList());
        }).ToList();
        return new ChartDto(key, "line", "count", result);
    }

    private static string FullName(string? first, string? last) => $"{first} {last}".Trim();

    private static string StatusOf(bool accepted, bool active) => !accepted ? "pending" : active ? "active" : "inactive";

    private static string ContestStatusKey(Contest c, DateTime now) =>
        ContestLifecycle.GetStatus(c.Status, c.StartAt, c.EndAt, now).ToString().ToLowerInvariant();

    private sealed record ContestLite(int Id, string Title, ContestStatus Status, DateTime StartAt, DateTime EndAt, Difficulty Difficulty, int? TrainerId);

    private async Task<List<ContestLite>> ContestsLiteAsync(IQueryable<Contest> q, CancellationToken ct) =>
        await q.Select(c => new ContestLite(c.Id, c.Title, c.Status, c.StartAt, c.EndAt, c.Difficulty, c.TrainerId)).ToListAsync(ct);

    private static string StatusOf(ContestLite c, DateTime now) =>
        ContestLifecycle.GetStatus(c.Status, c.StartAt, c.EndAt, now).ToString().ToLowerInvariant();

    private async Task<Dictionary<int, string>> TrainerNamesAsync(IEnumerable<int> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return [];
        return (await db.Trainers.AsNoTracking().Where(t => list.Contains(t.Id))
                .Select(t => new { t.Id, t.User.FirstName, t.User.LastName }).ToListAsync(ct))
            .ToDictionary(t => t.Id, t => FullName(t.FirstName, t.LastName));
    }

    // ================================================================== overview

    private async Task<(string, List<KpiDto>, List<ChartDto>, TableDto?)> OverviewAsync(ReportScope sc, CancellationToken ct)
    {
        var students = sc.Students();
        var s = await students.GroupBy(_ => 1).Select(g => new
        {
            Total = g.Count(),
            Active = g.Count(x => x.IsAccepted && x.User.IsActive),
            Inactive = g.Count(x => x.IsAccepted && !x.User.IsActive),
            Pending = g.Count(x => !x.IsAccepted),
        }).FirstOrDefaultAsync(ct);

        var t = await sc.Trainers().GroupBy(_ => 1).Select(g => new
        {
            Total = g.Count(),
            Active = g.Count(x => x.IsAccepted && x.User.IsActive),
            Inactive = g.Count(x => x.IsAccepted && !x.User.IsActive),
            Pending = g.Count(x => !x.IsAccepted),
        }).FirstOrDefaultAsync(ct);

        var groups = await sc.Groups().GroupBy(_ => 1)
            .Select(g => new { Total = g.Count(), Archived = g.Count(x => x.IsArchived) }).FirstOrDefaultAsync(ct);

        var contests = await ContestsLiteAsync(sc.Contests(), ct);
        var byStatus = contests.GroupBy(c => StatusOf(c, sc.Now)).ToDictionary(g => g.Key, g => g.Count());

        var problems = await sc.Problems().GroupBy(_ => 1)
            .Select(g => new { Total = g.Count(), Families = g.Select(p => p.OriginProblemId ?? p.ID).Distinct().Count() })
            .FirstOrDefaultAsync(ct);

        var contestSubs = sc.ContestSubs().Where(ps => ps.IsPublished);
        var bankSubs = sc.BankSubs().Where(b => b.IsPublished);
        var cAgg = await contestSubs.GroupBy(_ => 1).Select(g => new
        {
            Total = g.Count(),
            Graded = g.Count(x => x.Score != null),
        }).FirstOrDefaultAsync(ct);
        var bankTotal = await bankSubs.CountAsync(ct);

        var eligible = sc.EligibleStudents();
        var eligibleCount = await eligible.CountAsync(ct);
        var cIds = sc.ContestSubs().Select(ps => ps.StudentId);
        var bIds = sc.BankSubs().Where(b => b.IsPublished).Select(b => b.StudentId);
        var activeCount = await eligible.CountAsync(x => cIds.Contains(x.Id) || bIds.Contains(x.Id), ct);

        var contestTotal = cAgg?.Total ?? 0;
        var graded = cAgg?.Graded ?? 0;
        var accountsActive = (s?.Active ?? 0) + (t?.Active ?? 0);
        var accountsInactive = (s?.Inactive ?? 0) + (t?.Inactive ?? 0);

        var kpis = new List<KpiDto>
        {
            K("totalStudents", s?.Total ?? 0),
            K("totalTrainers", t?.Total ?? 0),
            K("activeAccounts", accountsActive),
            K("inactiveAccounts", accountsInactive),
            K("pendingApprovals", (s?.Pending ?? 0) + (t?.Pending ?? 0)),
            K("totalGroups", groups?.Total ?? 0),
            K("activeGroups", (groups?.Total ?? 0) - (groups?.Archived ?? 0)),
            K("archivedGroups", groups?.Archived ?? 0),
            K("totalContests", contests.Count),
            K("contestsUpcoming", byStatus.GetValueOrDefault("upcoming")),
            K("contestsRunning", byStatus.GetValueOrDefault("running")),
            K("contestsEnded", byStatus.GetValueOrDefault("ended")),
            K("contestsCancelled", byStatus.GetValueOrDefault("cancelled")),
            K("totalProblems", problems?.Total ?? 0),
            K("problemFamilies", problems?.Families ?? 0),
            K("totalSubmissions", contestTotal + bankTotal, "period"),
            K("bankSubmissions", bankTotal, "period"),
            K("contestSubmissions", contestTotal, "period"),
            K("gradedSubmissions", graded, "period"),
            K("pendingGrading", contestTotal - graded, "period"),
            Pct("participationRate", Rate(activeCount, eligibleCount)),
        };

        var charts = new List<ChartDto>
        {
            Cat("contestStatus", "donut", new[] { "upcoming", "running", "ended", "cancelled" }.Select(k => (k, (long)byStatus.GetValueOrDefault(k)))),
            Cat("accountStatus", "donut", [("active", accountsActive), ("inactive", accountsInactive), ("pending", (long)((s?.Pending ?? 0) + (t?.Pending ?? 0)))]),
            Trend(sc, "submissionsTrend",
                ("contest", await DaysAsync(contestSubs.Select(ps => ps.SubmittedAt), ct)),
                ("bank", await DaysAsync(bankSubs.Select(b => b.SubmittedAt), ct))),
        };
        return ("main", kpis, charts, null);
    }

    // ================================================================== students

    private static readonly string[] StudentSorts =
        ["name", "city", "school", "grade", "contestSubmissions", "bankSubmissions", "totalSubmissions", "lifetimeSolved", "lifetimePoints"];

    private async Task<(string, List<KpiDto>, List<ChartDto>, TableDto?)> StudentsAsync(ReportScope sc, Paging p, CancellationToken ct)
    {
        SortCheck(sc, StudentSorts);
        var view = sc.F.View is "active" or "nosubmissions" ? sc.F.View : "directory";

        var students = sc.Students();
        var eligible = sc.EligibleStudents();
        var contestAll = sc.ContestSubs();
        var bankAll = sc.BankSubs().Where(b => b.IsPublished);
        var cIds = contestAll.Select(ps => ps.StudentId);
        var bIds = bankAll.Select(b => b.StudentId);

        var total = await students.CountAsync(ct);
        var eligibleCount = await eligible.CountAsync(ct);
        var activeCount = await eligible.CountAsync(x => cIds.Contains(x.Id) || bIds.Contains(x.Id), ct);
        var rankedCount = await StudentStatistics.RankingPool(db).CountAsync(ct);

        var status = await students.GroupBy(_ => 1).Select(g => new
        {
            Active = g.Count(x => x.IsAccepted && x.User.IsActive),
            Inactive = g.Count(x => x.IsAccepted && !x.User.IsActive),
            Pending = g.Count(x => !x.IsAccepted),
        }).FirstOrDefaultAsync(ct);

        var kpis = new List<KpiDto>
        {
            K("totalStudents", total),
            K("activeStudents", activeCount, "period"),
            K("noSubmissionStudents", eligibleCount - activeCount, "period"),
            Pct("participationRate", Rate(activeCount, eligibleCount)),
            K("rankedStudents", rankedCount, "lifetime"),
        };

        async Task<List<(string, long)>> Top(IQueryable<Student> q, System.Linq.Expressions.Expression<Func<Student, string>> key) =>
            (await q.GroupBy(key).Select(g => new { g.Key, N = g.Count() }).OrderByDescending(x => x.N).ThenBy(x => x.Key)
                .Take(ChartTop).ToListAsync(ct)).Select(x => (x.Key, (long)x.N)).ToList();

        var topPoints = await students.Where(s => s.IsAccepted)
            .OrderByDescending(s => s.TotalPoints).ThenBy(s => s.Id).Take(ChartTop)
            .Select(s => new { s.User.FirstName, s.User.LastName, s.TotalPoints }).ToListAsync(ct);

        var charts = new List<ChartDto>
        {
            Cat("byCity", "bar", await Top(students, s => s.City)),
            Cat("byGrade", "bar", await Top(students, s => s.GradeLevel)),
            Cat("bySchool", "bar", await Top(students, s => s.SchoolName)),
            Cat("accountStatus", "donut", [("active", status?.Active ?? 0), ("inactive", status?.Inactive ?? 0), ("pending", status?.Pending ?? 0)]),
            Cat("topPoints", "bar", topPoints.Select(x => (FullName(x.FirstName, x.LastName), (long)x.TotalPoints))),
            Trend(sc, "activityTrend",
                ("contest", await DaysAsync(contestAll.Where(ps => ps.IsPublished).Select(ps => ps.SubmittedAt), ct)),
                ("bank", await DaysAsync(bankAll.Select(b => b.SubmittedAt), ct))),
        };

        // Table. Period counts come from grouped sub-queries so sorting and paging stay in the database.
        var contestCounts = contestAll.Where(ps => ps.IsPublished).GroupBy(ps => ps.StudentId)
            .Select(g => new { StudentId = g.Key, N = g.Count() });
        var bankCounts = bankAll.GroupBy(b => b.StudentId).Select(g => new { StudentId = g.Key, N = g.Count() });

        var baseQuery = view == "nosubmissions" ? eligible.Where(x => !cIds.Contains(x.Id) && !bIds.Contains(x.Id)) : students;
        if (sc.F.Search != null)
        {
            var term = sc.F.Search;
            baseQuery = baseQuery.Where(x => (x.User.FirstName + " " + x.User.LastName).Contains(term) ||
                                             x.User.UserName.Contains(term) || x.SchoolName.Contains(term) || x.City.Contains(term));
        }

        var joined =
            from s in baseQuery
            join c in contestCounts on s.Id equals c.StudentId into cj
            from c in cj.DefaultIfEmpty()
            join b in bankCounts on s.Id equals b.StudentId into bj
            from b in bj.DefaultIfEmpty()
            select new
            {
                s.Id,
                s.User.FirstName,
                s.User.LastName,
                s.User.UserName,
                s.City,
                s.SchoolName,
                s.GradeLevel,
                s.IsAccepted,
                s.User.IsActive,
                s.ProblemSolved,
                s.TotalPoints,
                s.JoinYear,
                Contest = (int?)c.N ?? 0,
                Bank = (int?)b.N ?? 0,
            };

        if (view == "active") joined = joined.Where(x => x.Contest + x.Bank > 0);

        var by = sc.F.SortBy?.ToLowerInvariant() ?? (view == "active" ? "totalsubmissions" : "name");
        var desc = Desc(sc, by is "totalsubmissions" or "lifetimepoints" or "lifetimesolved" or "contestsubmissions" or "banksubmissions");
        var ordered = by switch
        {
            "city" => desc ? joined.OrderByDescending(x => x.City) : joined.OrderBy(x => x.City),
            "school" => desc ? joined.OrderByDescending(x => x.SchoolName) : joined.OrderBy(x => x.SchoolName),
            "grade" => desc ? joined.OrderByDescending(x => x.GradeLevel) : joined.OrderBy(x => x.GradeLevel),
            "contestsubmissions" => desc ? joined.OrderByDescending(x => x.Contest) : joined.OrderBy(x => x.Contest),
            "banksubmissions" => desc ? joined.OrderByDescending(x => x.Bank) : joined.OrderBy(x => x.Bank),
            "totalsubmissions" => desc ? joined.OrderByDescending(x => x.Contest + x.Bank) : joined.OrderBy(x => x.Contest + x.Bank),
            "lifetimesolved" => desc ? joined.OrderByDescending(x => x.ProblemSolved) : joined.OrderBy(x => x.ProblemSolved),
            "lifetimepoints" => desc ? joined.OrderByDescending(x => x.TotalPoints) : joined.OrderBy(x => x.TotalPoints),
            _ => desc ? joined.OrderByDescending(x => x.FirstName).ThenByDescending(x => x.LastName) : joined.OrderBy(x => x.FirstName).ThenBy(x => x.LastName),
        };

        var count = await ordered.CountAsync(ct);
        if (p.All && count > p.MaxRows) throw TooLarge(p);
        var page = await ordered.ThenBy(x => x.Id).Skip(p.Skip).Take(p.Take).ToListAsync(ct);

        var ids = page.Select(x => x.Id).ToList();
        var breakdown = new Dictionary<int, SolvedBreakdown>();
        var ranks = new Dictionary<int, int?>();
        foreach (var chunk in ids.Chunk(1000))
        {
            foreach (var kv in await stats.BreakdownAsync(chunk)) breakdown[kv.Key] = kv.Value;
            foreach (var kv in await stats.RanksAsync(chunk)) ranks[kv.Key] = kv.Value;
        }

        var columns = new List<string>
        {
            "id", "fullName", "userName", "city", "school", "grade", "status", "contestSubmissions", "bankSubmissions",
            "lifetimeSolved", "lifetimeBankSolved", "lifetimeContestSolved", "lifetimePoints", "rank", "joinYear",
        };
        var data = page.Select(x => new List<object?>
        {
            x.Id, FullName(x.FirstName, x.LastName), x.UserName, x.City, x.SchoolName, x.GradeLevel,
            StatusOf(x.IsAccepted, x.IsActive), x.Contest, x.Bank,
            x.ProblemSolved, breakdown.GetValueOrDefault(x.Id)?.BankSolved, breakdown.GetValueOrDefault(x.Id)?.ContestSolved,
            x.TotalPoints, ranks.GetValueOrDefault(x.Id), x.JoinYear.Year,
        }).ToList();

        return (view, kpis, charts, new TableDto(columns, data, count, p.All ? 1 : p.Page, p.All ? Math.Max(count, 1) : p.PageSize));
    }
}
