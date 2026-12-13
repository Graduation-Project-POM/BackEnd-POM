using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MIO.Core.DTOs.ReportDTOs;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO2.Core.Entities;

namespace MIO.Infrastructure.Services;

public sealed partial class ReportService
{
    private sealed class NullsLast : IComparer<object?>
    {
        public int Compare(object? a, object? b)
        {
            if (a is null && b is null) return 0;
            if (a is null) return 1;
            if (b is null) return -1;
            if (a is string sa && b is string sb) return string.Compare(sa, sb, StringComparison.CurrentCultureIgnoreCase);
            return Comparer<object>.Default.Compare(a, b);
        }
    }

    /// <summary>In-memory ordering for the small catalog reports (nulls always last, id as a stable tie-breaker).</summary>
    private static List<T> Ordered<T>(List<T> rows, ReportScope sc, string defaultKey, bool defaultDesc,
        Dictionary<string, Func<T, object?>> keys, Func<T, int> id)
    {
        var key = (sc.F.SortBy ?? defaultKey).ToLowerInvariant();
        if (!keys.TryGetValue(key, out var selector))
            throw new AppException("INVALID_SORT", "Unsupported sortBy for this report.", StatusCodes.Status400BadRequest);
        var desc = Desc(sc, defaultDesc);
        var cmp = new NullsLast();
        // Nulls stay last in both directions.
        var withValue = rows.Where(r => selector(r) is not null);
        var without = rows.Where(r => selector(r) is null).OrderBy(id);
        var sorted = desc
            ? withValue.OrderByDescending(selector, cmp).ThenBy(id)
            : withValue.OrderBy(selector, cmp).ThenBy(id);
        return sorted.Concat(without).ToList();
    }

    // ================================================================== trainers

    private sealed record TrainerRow(int Id, string Name, string Specialization, string Status, int Groups, int ActiveGroups,
        int Students, int Contests, int Submitted, int Graded, int Pending, double? TurnaroundHours);

    private async Task<(string, List<KpiDto>, List<ChartDto>, TableDto?)> TrainersAsync(ReportScope sc, Paging p, CancellationToken ct)
    {
        var q = sc.Trainers();
        if (sc.F.Search != null)
        {
            var term = sc.F.Search;
            q = q.Where(t => (t.User.FirstName + " " + t.User.LastName).Contains(term) || t.User.UserName.Contains(term) || t.Specialization.Contains(term));
        }
        var trainers = await q.Select(t => new { t.Id, t.User.FirstName, t.User.LastName, t.Specialization, t.IsAccepted, t.User.IsActive })
            .ToListAsync(ct);
        var ids = trainers.Select(t => t.Id).ToList();

        var groups = (await sc.Groups().Where(g => g.TrainerId != null && ids.Contains(g.TrainerId.Value))
            .GroupBy(g => g.TrainerId).Select(g => new { Id = g.Key!.Value, Total = g.Count(), Active = g.Count(x => !x.IsArchived) })
            .ToListAsync(ct)).ToDictionary(x => x.Id);

        var memberQuery = db.GroupStudents.AsNoTracking()
            .Where(gs => !gs.Group.IsArchived && gs.Group.TrainerId != null && ids.Contains(gs.Group.TrainerId.Value));
        if (sc.F.GroupId != null) { var g = sc.F.GroupId.Value; memberQuery = memberQuery.Where(gs => gs.GroupId == g); }
        var students = (await memberQuery.GroupBy(gs => gs.Group.TrainerId)
            .Select(g => new { Id = g.Key!.Value, N = g.Select(x => x.StudentId).Distinct().Count() }).ToListAsync(ct)).ToDictionary(x => x.Id, x => x.N);
        var distinctStudents = await memberQuery.Select(gs => gs.StudentId).Distinct().CountAsync(ct);

        var contests = (await sc.Contests().Where(c => c.TrainerId != null && ids.Contains(c.TrainerId.Value))
            .GroupBy(c => c.TrainerId).Select(g => new { Id = g.Key!.Value, N = g.Count() }).ToListAsync(ct)).ToDictionary(x => x.Id, x => x.N);

        var owned = sc.ContestSubs().Where(ps => ps.IsPublished && ps.Contest.TrainerId != null && ids.Contains(ps.Contest.TrainerId.Value));
        var subs = (await owned.GroupBy(ps => ps.Contest.TrainerId)
            .Select(g => new { Id = g.Key!.Value, Total = g.Count(), Graded = g.Count(x => x.Score != null) }).ToListAsync(ct)).ToDictionary(x => x.Id);

        // Turnaround is measured over submissions graded inside the period (by GradedAt), and only where GradedAt >= SubmittedAt.
        var gradedInPeriod = sc.ContestSubs(PeriodOn.Graded)
            .Where(ps => ps.IsPublished && ps.GradedAt >= ps.SubmittedAt && ps.Contest.TrainerId != null && ids.Contains(ps.Contest.TrainerId.Value));
        var turnaround = (await gradedInPeriod.GroupBy(ps => ps.Contest.TrainerId)
            .Select(g => new { Id = g.Key!.Value, Minutes = g.Average(x => (double)EF.Functions.DateDiffMinute(x.SubmittedAt, x.GradedAt!.Value)) })
            .ToListAsync(ct)).ToDictionary(x => x.Id, x => x.Minutes);
        var overallMinutes = await gradedInPeriod
            .Select(ps => (double?)EF.Functions.DateDiffMinute(ps.SubmittedAt, ps.GradedAt!.Value)).AverageAsync(ct);

        var rows = trainers.Select(t =>
        {
            var sub = subs.GetValueOrDefault(t.Id);
            return new TrainerRow(t.Id, FullName(t.FirstName, t.LastName), t.Specialization, StatusOf(t.IsAccepted, t.IsActive),
                groups.GetValueOrDefault(t.Id)?.Total ?? 0, groups.GetValueOrDefault(t.Id)?.Active ?? 0,
                students.GetValueOrDefault(t.Id), contests.GetValueOrDefault(t.Id),
                sub?.Total ?? 0, sub?.Graded ?? 0, (sub?.Total ?? 0) - (sub?.Graded ?? 0),
                turnaround.TryGetValue(t.Id, out var m) ? Math.Round(m / 60.0, 1) : null);
        }).ToList();

        var kpis = new List<KpiDto>
        {
            K("totalTrainers", rows.Count),
            K("assignedGroups", rows.Sum(r => r.Groups)),
            K("assignedStudents", distinctStudents),
            K("ownedContests", rows.Sum(r => r.Contests)),
            K("ownedSubmissions", rows.Sum(r => r.Submitted), "period"),
            K("gradedSubmissions", rows.Sum(r => r.Graded), "period"),
            K("pendingEvaluations", rows.Sum(r => r.Pending), "period"),
            new("avgTurnaroundHours", overallMinutes == null ? null : Math.Round((decimal)overallMinutes.Value / 60m, 1), "hours", "period"),
        };

        var top = rows.OrderByDescending(r => r.Submitted).ThenBy(r => r.Id).Take(ChartTop).ToList();
        var charts = new List<ChartDto>
        {
            new("gradedVsPending", "bar", "count",
            [
                new SeriesDto("graded", top.Select(r => new PointDto(r.Name, r.Graded)).ToList()),
                new SeriesDto("pending", top.Select(r => new PointDto(r.Name, r.Pending)).ToList()),
            ]),
            Trend(sc, "gradingTrend",
                ("graded", await DaysAsync(sc.ContestSubs(PeriodOn.Graded)
                    .Where(ps => ps.IsPublished && ps.Contest.TrainerId != null && ids.Contains(ps.Contest.TrainerId.Value))
                    .Select(ps => ps.GradedAt!.Value), ct))),
        };

        var keys = new Dictionary<string, Func<TrainerRow, object?>>
        {
            ["name"] = r => r.Name, ["groups"] = r => r.Groups, ["students"] = r => r.Students, ["contests"] = r => r.Contests,
            ["submissions"] = r => r.Submitted, ["graded"] = r => r.Graded, ["pending"] = r => r.Pending, ["turnaround"] = r => r.TurnaroundHours,
        };
        var ordered = Ordered(rows, sc, "name", false, keys, r => r.Id);
        var table = PageRows(
            ["id", "fullName", "specialization", "status", "groups", "activeGroups", "students", "contests", "submissions", "graded", "pending", "avgTurnaroundHours"],
            ordered.Select(r => new List<object?>
            {
                r.Id, r.Name, r.Specialization, r.Status, r.Groups, r.ActiveGroups, r.Students, r.Contests, r.Submitted, r.Graded, r.Pending, r.TurnaroundHours,
            }).ToList(), p);
        return ("main", kpis, charts, table);
    }

    // ================================================================== groups

    private sealed record GroupRow(int Id, string Name, string Status, string? Trainer, DateOnly StartDate, int Students, int Contests,
        decimal? Participation, int Submissions, decimal? AvgScore);

    private async Task<(string, List<KpiDto>, List<ChartDto>, TableDto?)> GroupsAsync(ReportScope sc, Paging p, CancellationToken ct)
    {
        var q = sc.Groups();
        if (sc.F.Search != null) { var term = sc.F.Search; q = q.Where(g => g.Name.Contains(term)); }
        var groups = await q.Select(g => new { g.Id, g.Name, g.IsArchived, g.StartDate, g.TrainerId }).ToListAsync(ct);
        var ids = groups.Select(g => g.Id).ToList();
        var trainerNames = await TrainerNamesAsync(groups.Where(g => g.TrainerId != null).Select(g => g.TrainerId!.Value), ct);

        var studentScope = sc.Students(includeTrainer: false, includeContest: false);
        var members = db.GroupStudents.AsNoTracking()
            .Where(gs => ids.Contains(gs.GroupId) && studentScope.Any(s => s.Id == gs.StudentId));
        var memberCounts = (await members.GroupBy(gs => gs.GroupId).Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync(ct))
            .ToDictionary(x => x.Id, x => x.N);

        var groupContests = db.GroupContests.AsNoTracking().Where(gc => ids.Contains(gc.GroupId) && !gc.Contest.IsDeleted);
        if (sc.F.ContestId != null) { var c = sc.F.ContestId.Value; groupContests = groupContests.Where(gc => gc.ContestId == c); }
        var contestCounts = (await groupContests.GroupBy(gc => gc.GroupId).Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync(ct))
            .ToDictionary(x => x.Id, x => x.N);

        // Member x contest-of-the-group x that member's submissions to that contest. Cancelled contests never count.
        var activity =
            from gs in members
            join gc in groupContests.Where(gc => gc.Contest.Status != ContestStatus.Cancelled) on gs.GroupId equals gc.GroupId
            join ps in db.ProblemStudents.AsNoTracking() on new { gc.ContestId, gs.StudentId } equals new { ps.ContestId, ps.StudentId }
            join pr in db.Problems.AsNoTracking() on ps.ProblemId equals pr.ID
            select new { gs.GroupId, ps.StudentId, ps.IsPublished, ps.Score, pr.Points, ps.SubmittedAt };
        var activityInPeriod = sc.InPeriod(activity, x => x.SubmittedAt);
        var perGroup = (await activityInPeriod.GroupBy(x => x.GroupId).Select(g => new
        {
            Id = g.Key,
            Participants = g.Select(x => x.StudentId).Distinct().Count(),
            Subs = g.Count(x => x.IsPublished),
            Earned = g.Sum(x => x.IsPublished && x.Score != null ? (long)x.Score.Value : 0L),
            Max = g.Sum(x => x.IsPublished && x.Score != null ? (long)x.Points : 0L),
        }).ToListAsync(ct)).ToDictionary(x => x.Id);

        var rows = groups.Select(g =>
        {
            var a = perGroup.GetValueOrDefault(g.Id);
            var n = memberCounts.GetValueOrDefault(g.Id);
            return new GroupRow(g.Id, g.Name, g.IsArchived ? "archived" : "active",
                g.TrainerId != null ? trainerNames.GetValueOrDefault(g.TrainerId.Value) : null, g.StartDate, n,
                contestCounts.GetValueOrDefault(g.Id), Rate(a?.Participants ?? 0, n), a?.Subs ?? 0, a == null ? null : Weighted(a.Earned, a.Max));
        }).ToList();

        var distinctMembers = await members.Select(gs => gs.StudentId).Distinct().CountAsync(ct);
        var kpis = new List<KpiDto>
        {
            K("totalGroups", rows.Count),
            K("activeGroups", rows.Count(r => r.Status == "active")),
            K("archivedGroups", rows.Count(r => r.Status == "archived")),
            K("groupStudents", distinctMembers),
            K("groupContests", rows.Sum(r => r.Contests)),
            K("totalSubmissions", rows.Sum(r => r.Submissions), "period"),
        };

        var top = rows.OrderByDescending(r => r.Students).ThenBy(r => r.Id).Take(ChartTop).ToList();
        var charts = new List<ChartDto>
        {
            Cat("groupStatus", "donut", [("active", rows.Count(r => r.Status == "active")), ("archived", rows.Count(r => r.Status == "archived"))]),
            new("participation", "bar", "percent", [new SeriesDto("participation", top.Select(r => new PointDto(r.Name, r.Participation)).ToList())]),
            new("groupSubmissions", "bar", "count", [new SeriesDto("submissions", top.Select(r => new PointDto(r.Name, r.Submissions)).ToList())]),
        };

        var keys = new Dictionary<string, Func<GroupRow, object?>>
        {
            ["name"] = r => r.Name, ["status"] = r => r.Status, ["startdate"] = r => r.StartDate, ["students"] = r => r.Students,
            ["contests"] = r => r.Contests, ["participation"] = r => r.Participation, ["submissions"] = r => r.Submissions, ["avgscore"] = r => r.AvgScore,
        };
        var table = PageRows(
            ["id", "name", "status", "trainer", "startDate", "students", "contests", "participationRate", "submissions", "avgScoreWeighted"],
            Ordered(rows, sc, "name", false, keys, r => r.Id).Select(r => new List<object?>
            {
                r.Id, r.Name, r.Status, r.Trainer, r.StartDate.ToString("yyyy-MM-dd"), r.Students, r.Contests, r.Participation, r.Submissions, r.AvgScore,
            }).ToList(), p);
        return ("main", kpis, charts, table);
    }

    // ================================================================== contests

    private sealed record ContestRow(int Id, string Title, string Status, string Difficulty, string? Trainer, DateTime StartAt, DateTime EndAt,
        int? Participants, int? Submitted, int? Graded, int? Pending, decimal? AvgScore, int? HighScore, int? LowScore, decimal? AvgWeighted);

    private async Task<(string, List<KpiDto>, List<ChartDto>, TableDto?)> ContestsAsync(ReportScope sc, Paging p, CancellationToken ct)
    {
        var q = sc.Contests();
        if (sc.F.Search != null) { var term = sc.F.Search; q = q.Where(c => c.Title.Contains(term)); }
        var contests = await ContestsLiteAsync(q, ct);
        var ids = contests.Select(c => c.Id).ToList();
        var trainerNames = await TrainerNamesAsync(contests.Where(c => c.TrainerId != null).Select(c => c.TrainerId!.Value), ct);

        // All of a contest's submissions (not date-filtered): a contest is selected by when it starts.
        var subs = sc.ContestSubs(PeriodOn.None).Where(ps => ids.Contains(ps.ContestId));
        var subsPts = from ps in subs
                      join pr in db.Problems.AsNoTracking() on ps.ProblemId equals pr.ID
                      select new { ps.ContestId, ps.StudentId, ps.IsPublished, ps.Score, pr.Points };
        var agg = (await subsPts.GroupBy(ps => ps.ContestId).Select(g => new
        {
            Id = g.Key,
            Participants = g.Select(x => x.StudentId).Distinct().Count(),
            Submitted = g.Count(x => x.IsPublished),
            Graded = g.Count(x => x.IsPublished && x.Score != null),
            Earned = g.Sum(x => x.IsPublished && x.Score != null ? (long)x.Score.Value : 0L),
            Max = g.Sum(x => x.IsPublished && x.Score != null ? (long)x.Points : 0L),
        }).ToListAsync(ct)).ToDictionary(x => x.Id);

        // Score of a participant = points earned across the contest's graded solutions.
        var perStudent = (await subs.Where(ps => ps.IsPublished && ps.Score != null)
            .GroupBy(ps => new { ps.ContestId, ps.StudentId })
            .Select(g => new { g.Key.ContestId, Total = g.Sum(x => (long)x.Score!.Value) }).ToListAsync(ct))
            .GroupBy(x => x.ContestId).ToDictionary(g => g.Key, g => g.Select(x => x.Total).ToList());

        var rows = contests.Select(c =>
        {
            var cancelled = c.Status == ContestStatus.Cancelled;
            var a = agg.GetValueOrDefault(c.Id);
            var totals = perStudent.GetValueOrDefault(c.Id);
            // Cancelled contests are excluded by the business rules, so their figures are unavailable (null), not 0.
            return new ContestRow(c.Id, c.Title, StatusOf(c, sc.Now), c.Difficulty.ToString().ToLowerInvariant(),
                c.TrainerId != null ? trainerNames.GetValueOrDefault(c.TrainerId.Value) : null, c.StartAt, c.EndAt,
                cancelled ? null : a?.Participants ?? 0, cancelled ? null : a?.Submitted ?? 0, cancelled ? null : a?.Graded ?? 0,
                cancelled ? null : (a?.Submitted ?? 0) - (a?.Graded ?? 0),
                totals is { Count: > 0 } ? Math.Round((decimal)totals.Average(), 1) : null,
                totals is { Count: > 0 } ? (int)totals.Max() : null, totals is { Count: > 0 } ? (int)totals.Min() : null,
                a == null ? null : Weighted(a.Earned, a.Max));
        }).ToList();

        var live = rows.Where(r => r.Status != "cancelled").ToList();
        var distinctParticipants = await subs.Select(ps => ps.StudentId).Distinct().CountAsync(ct);
        var byStatus = rows.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count());
        var earned = agg.Values.Sum(x => x.Earned);
        var max = agg.Values.Sum(x => x.Max);

        var kpis = new List<KpiDto>
        {
            K("totalContests", rows.Count),
            K("contestsUpcoming", byStatus.GetValueOrDefault("upcoming")),
            K("contestsRunning", byStatus.GetValueOrDefault("running")),
            K("contestsEnded", byStatus.GetValueOrDefault("ended")),
            K("contestsCancelled", byStatus.GetValueOrDefault("cancelled")),
            K("distinctParticipants", distinctParticipants, "lifetime"),
            K("totalSubmissions", live.Sum(r => r.Submitted ?? 0), "lifetime"),
            K("gradedSubmissions", live.Sum(r => r.Graded ?? 0), "lifetime"),
            K("pendingGrading", live.Sum(r => r.Pending ?? 0), "lifetime"),
            Pct("avgScoreWeighted", Weighted(earned, max), "lifetime"),
        };

        var topP = live.OrderByDescending(r => r.Participants).ThenBy(r => r.Id).Take(ChartTop).ToList();
        var topS = live.Where(r => r.AvgWeighted != null).OrderByDescending(r => r.AvgWeighted).ThenBy(r => r.Id).Take(ChartTop).ToList();
        var charts = new List<ChartDto>
        {
            Cat("contestStatus", "donut", new[] { "upcoming", "running", "ended", "cancelled" }.Select(k => (k, (long)byStatus.GetValueOrDefault(k)))),
            new("participantsPerContest", "bar", "count", [new SeriesDto("participants", topP.Select(r => new PointDto(r.Title, r.Participants)).ToList())]),
            new("scoreComparison", "bar", "percent", [new SeriesDto("avgScoreWeighted", topS.Select(r => new PointDto(r.Title, r.AvgWeighted)).ToList())]),
            Trend(sc, "participationTrend",
                ("submissions", await DaysAsync(sc.ContestSubs().Where(ps => ps.IsPublished && ids.Contains(ps.ContestId)).Select(ps => ps.SubmittedAt), ct))),
        };

        var keys = new Dictionary<string, Func<ContestRow, object?>>
        {
            ["title"] = r => r.Title, ["status"] = r => r.Status, ["difficulty"] = r => r.Difficulty, ["startat"] = r => r.StartAt,
            ["endat"] = r => r.EndAt, ["participants"] = r => r.Participants, ["submissions"] = r => r.Submitted, ["graded"] = r => r.Graded,
            ["pending"] = r => r.Pending, ["avgscore"] = r => r.AvgScore, ["avgweighted"] = r => r.AvgWeighted,
        };
        var table = PageRows(
            ["id", "title", "status", "difficulty", "trainer", "startAt", "endAt", "participants", "submissions", "graded", "pending",
             "avgScore", "highestScore", "lowestScore", "avgScoreWeighted"],
            Ordered(rows, sc, "startat", true, keys, r => r.Id).Select(r => new List<object?>
            {
                r.Id, r.Title, r.Status, r.Difficulty, r.Trainer, r.StartAt, r.EndAt, r.Participants, r.Submitted, r.Graded, r.Pending,
                r.AvgScore, r.HighScore, r.LowScore, r.AvgWeighted,
            }).ToList(), p);
        return ("main", kpis, charts, table);
    }

    // ================================================================== problem bank

    private sealed record ProblemRow(int Id, string Title, int Version, int FamilyId, string Topic, string Difficulty, string Source,
        string Published, int Attempts, int BankAttempts, int ContestAttempts, int Solvers, decimal? AvgWeighted, int Lifetime);

    private async Task<(string, List<KpiDto>, List<ChartDto>, TableDto?)> ProblemsAsync(ReportScope sc, Paging p, CancellationToken ct)
    {
        var view = sc.F.View is "nosubmissions" ? "nosubmissions" : "directory";
        var q = sc.Problems();
        if (sc.F.Search != null) { var term = sc.F.Search; q = q.Where(x => x.Title.Contains(term) || x.Topic.Contains(term)); }
        var problems = await q.Select(x => new
        {
            x.ID, x.Title, x.VersionNumber, Family = x.OriginProblemId ?? x.ID, x.Topic, x.Difficulty, x.IsBankProblem, x.IsPublished, x.SolvedCount,
        }).ToListAsync(ct);

        var pids = q.Select(x => x.ID);
        var contestSubs = sc.ContestSubs().Where(ps => ps.IsPublished && pids.Contains(ps.ProblemId));
        var bankSubs = sc.BankSubs().Where(b => b.IsPublished && pids.Contains(b.ProblemId));

        var contestPts = from ps in contestSubs
                         join pr in db.Problems.AsNoTracking() on ps.ProblemId equals pr.ID
                         select new { ps.ProblemId, ps.Score, pr.Points };
        var contest = (await contestPts.GroupBy(ps => ps.ProblemId).Select(g => new
        {
            Id = g.Key,
            N = g.Count(),
            Earned = g.Sum(x => x.Score != null ? (long)x.Score.Value : 0L),
            Max = g.Sum(x => x.Score != null ? (long)x.Points : 0L),
        }).ToListAsync(ct)).ToDictionary(x => x.Id);
        var bank = (await bankSubs.GroupBy(b => b.ProblemId).Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync(ct))
            .ToDictionary(x => x.Id, x => x.N);
        var solvers = (await bankSubs.Select(b => new { ProblemId = b.ProblemId, b.StudentId })
            .Union(contestSubs.Select(ps => new { ProblemId = ps.ProblemId, ps.StudentId }))
            .GroupBy(x => x.ProblemId).Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync(ct)).ToDictionary(x => x.Id, x => x.N);

        var all = problems.Select(x =>
        {
            var c = contest.GetValueOrDefault(x.ID);
            var b = bank.GetValueOrDefault(x.ID);
            return new ProblemRow(x.ID, x.Title, x.VersionNumber, x.Family, x.Topic, x.Difficulty.ToString().ToLowerInvariant(),
                x.IsBankProblem ? "bank" : "contest", x.IsPublished ? "published" : "draft", (c?.N ?? 0) + b, b, c?.N ?? 0,
                solvers.GetValueOrDefault(x.ID), c == null ? null : Weighted(c.Earned, c.Max), x.SolvedCount);
        }).ToList();

        var kpis = new List<KpiDto>
        {
            K("totalProblems", all.Count),
            K("problemFamilies", all.Select(r => r.FamilyId).Distinct().Count()),
            K("bankProblems", all.Count(r => r.Source == "bank")),
            K("contestProblems", all.Count(r => r.Source == "contest")),
            K("publishedProblems", all.Count(r => r.Published == "published")),
            K("draftProblems", all.Count(r => r.Published == "draft")),
            K("problemsWithoutSubmissions", all.Count(r => r.Attempts == 0), "period"),
            K("totalAttempts", all.Sum(r => r.Attempts), "period"),
            Pct("avgScoreWeighted", Weighted(contest.Values.Sum(v => v.Earned), contest.Values.Sum(v => v.Max))),
        };

        var topics = all.GroupBy(r => r.Topic).Select(g => (g.Key, (long)g.Count())).OrderByDescending(x => x.Item2).ThenBy(x => x.Key).Take(ChartTop);
        var topAttempted = all.Where(r => r.Attempts > 0).OrderByDescending(r => r.Attempts).ThenBy(r => r.Id).Take(ChartTop)
            .Select(r => ($"{r.Title} (v{r.Version})", (long)r.Attempts));
        var charts = new List<ChartDto>
        {
            Cat("byTopic", "bar", topics),
            Cat("byDifficulty", "donut", new[] { "easy", "medium", "hard" }.Select(k => (k, (long)all.Count(r => r.Difficulty == k)))),
            Cat("topAttempted", "bar", topAttempted),
            Trend(sc, "attemptsTrend",
                ("contest", await DaysAsync(contestSubs.Select(ps => ps.SubmittedAt), ct)),
                ("bank", await DaysAsync(bankSubs.Select(b => b.SubmittedAt), ct))),
        };

        var rows = view == "nosubmissions" ? all.Where(r => r.Attempts == 0).ToList() : all;
        var keys = new Dictionary<string, Func<ProblemRow, object?>>
        {
            ["title"] = r => r.Title, ["version"] = r => r.Version, ["topic"] = r => r.Topic, ["difficulty"] = r => r.Difficulty,
            ["source"] = r => r.Source, ["attempts"] = r => r.Attempts, ["solvers"] = r => r.Solvers, ["avgweighted"] = r => r.AvgWeighted,
            ["lifetime"] = r => r.Lifetime,
        };
        var table = PageRows(
            ["id", "title", "version", "familyId", "topic", "difficulty", "source", "published", "attempts", "bankAttempts", "contestAttempts",
             "solvers", "avgScoreWeighted", "lifetimeSolvers"],
            Ordered(rows, sc, "attempts", true, keys, r => r.Id).Select(r => new List<object?>
            {
                r.Id, r.Title, r.Version, r.FamilyId, r.Topic, r.Difficulty, r.Source, r.Published, r.Attempts, r.BankAttempts, r.ContestAttempts,
                r.Solvers, r.AvgWeighted, r.Lifetime,
            }).ToList(), p);
        return (view, kpis, charts, table);
    }
}
