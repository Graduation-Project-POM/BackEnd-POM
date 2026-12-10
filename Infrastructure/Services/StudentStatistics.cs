using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO2.Core.Entities;

namespace MIO.Infrastructure.Services;

public sealed record SolvedBreakdown(int BankSolved, int ContestSolved);

public sealed record GradeSummary(int GradedCount, int EarnedPoints, int MaxPoints)
{
    public decimal? AveragePercent => GradedCount == 0 || MaxPoints <= 0
        ? null
        : Math.Round(100m * EarnedPoints / MaxPoints, 1, MidpointRounding.AwayFromZero);
}

public class StudentStatistics(AppDbContext db, IConfiguration? configuration = null)
{
    public const int DefaultLockTimeoutMilliseconds = 15000;

    private int LockTimeoutMilliseconds =>
        configuration?.GetValue<int?>("Statistics:LockTimeoutMilliseconds") ?? DefaultLockTimeoutMilliseconds;

    public static IQueryable<ProblemBankSubmission> QualifyingBank(AppDbContext db) =>
        db.ProblemBankSubmissions.Where(b => b.IsPublished);

    public static IQueryable<ProblemStudent> QualifyingContest(AppDbContext db) =>
        db.ProblemStudents.Where(ps => ps.Contest.Status != ContestStatus.Cancelled);

    public static IQueryable<ProblemStudent> QualifyingGraded(AppDbContext db) =>
        QualifyingContest(db).Where(ps => ps.Score != null);

    public static IQueryable<Student> RankingPool(AppDbContext db) =>
        db.Students.Where(s =>
            s.IsAccepted &&
            s.User.RoleID == Role.Student &&
            s.User.IsActive &&
            (s.User.EmailVerifiedAt != null || s.User.EmailVerificationExempt));

    public async Task<Dictionary<int, SolvedBreakdown>> BreakdownAsync(IReadOnlyCollection<int> studentIds)
    {
        var ids = studentIds.Distinct().ToList();
        if (ids.Count == 0) return [];

        var bank = await QualifyingBank(db)
            .Where(b => ids.Contains(b.StudentId))
            .Select(b => new { b.StudentId, b.ProblemId })
            .Distinct()
            .GroupBy(x => x.StudentId)
            .Select(g => new { StudentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.StudentId, x => x.Count);

        var contest = await QualifyingContest(db)
            .Where(ps => ids.Contains(ps.StudentId))
            .Select(ps => new { ps.StudentId, ps.ProblemId })
            .Distinct()
            .GroupBy(x => x.StudentId)
            .Select(g => new { StudentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.StudentId, x => x.Count);

        return ids.ToDictionary(id => id, id => new SolvedBreakdown(
            bank.GetValueOrDefault(id), contest.GetValueOrDefault(id)));
    }

    public async Task<Dictionary<int, GradeSummary>> GradesAsync(IReadOnlyCollection<int> studentIds)
    {
        var ids = studentIds.Distinct().ToList();
        if (ids.Count == 0) return [];

        var rows = await QualifyingGraded(db)
            .Where(ps => ids.Contains(ps.StudentId))
            .GroupBy(ps => ps.StudentId)
            .Select(g => new
            {
                StudentId = g.Key,
                Count = g.Count(),
                Earned = g.Sum(ps => (long)ps.Score!.Value),
                Max = g.Sum(ps => (long)ps.Problem.Points),
            })
            .ToDictionaryAsync(x => x.StudentId);

        return ids.ToDictionary(id => id, id => rows.TryGetValue(id, out var r)
            ? new GradeSummary(r.Count, (int)Math.Min(r.Earned, int.MaxValue), (int)Math.Min(r.Max, int.MaxValue))
            : new GradeSummary(0, 0, 0));
    }

    public async Task<Dictionary<int, int?>> RanksAsync(IReadOnlyCollection<int> studentIds)
    {
        var ids = studentIds.Distinct().ToList();
        var result = ids.ToDictionary(id => id, _ => (int?)null);
        if (ids.Count == 0) return result;

        var pool = RankingPool(db);
        var ranked = await pool
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.TotalPoints })
            .ToListAsync();
        if (ranked.Count == 0) return result;

        var thresholds = ranked.Select(r => r.TotalPoints).Distinct().ToList();
        if (thresholds.Count == 1)
        {
            var points = thresholds[0];
            var ahead = await pool.CountAsync(s => s.TotalPoints > points);
            foreach (var r in ranked) result[r.Id] = ahead + 1;
            return result;
        }

        var lowest = thresholds.Min();
        var above = await pool.Where(s => s.TotalPoints > lowest).Select(s => s.TotalPoints).ToListAsync();
        above.Sort();
        foreach (var r in ranked)
            result[r.Id] = above.Count - UpperBound(above, r.TotalPoints) + 1;
        return result;
    }

    private static int UpperBound(List<int> sorted, int value)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (sorted[mid] <= value) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    public async Task<Dictionary<int, int>> GroupSolvedAsync(int groupId)
    {
        var groupContestIds = db.GroupContests.Where(gc => gc.GroupId == groupId).Select(gc => gc.ContestId);
        var memberIds = db.GroupStudents.Where(gs => gs.GroupId == groupId).Select(gs => gs.StudentId);

        return await QualifyingContest(db)
            .Where(ps => groupContestIds.Contains(ps.ContestId) && memberIds.Contains(ps.StudentId))
            .Select(ps => new { ps.StudentId, ps.ProblemId })
            .Distinct()
            .GroupBy(x => x.StudentId)
            .Select(g => new { StudentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.StudentId, x => x.Count);
    }

    public async Task RecomputeStudentsAsync(IReadOnlyCollection<int> studentIds)
    {
        var ids = studentIds.Distinct().ToList();
        if (ids.Count == 0) return;
        EnsureTransaction();

        var bank = QualifyingBank(db);
        var contest = QualifyingContest(db);
        var graded = QualifyingGraded(db);

        await db.Students
            .Where(s => ids.Contains(s.Id))
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.ProblemSolved, s =>
                    bank.Where(b => b.StudentId == s.Id).Select(b => b.ProblemId)
                        .Union(contest.Where(ps => ps.StudentId == s.Id).Select(ps => ps.ProblemId))
                        .Count())
                .SetProperty(s => s.TotalPoints, s =>
                    graded.Where(ps => ps.StudentId == s.Id).Sum(ps => ps.Score) ?? 0));
    }

    public async Task RecomputeProblemsAsync(IReadOnlyCollection<int> problemIds)
    {
        var ids = problemIds.Distinct().ToList();
        if (ids.Count == 0) return;
        EnsureTransaction();

        var bank = QualifyingBank(db);
        var contest = QualifyingContest(db);

        await db.Problems
            .Where(p => ids.Contains(p.ID))
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.SolvedCount, p =>
                    bank.Where(b => b.ProblemId == p.ID).Select(b => b.StudentId)
                        .Union(contest.Where(ps => ps.ProblemId == p.ID).Select(ps => ps.StudentId))
                        .Count()));
    }

    public async Task RecomputeAsync(IReadOnlyCollection<int> studentIds, IReadOnlyCollection<int> problemIds)
    {
        await RecomputeStudentsAsync(studentIds);
        await RecomputeProblemsAsync(problemIds);
    }

    public Task LockContestAsync(int contestId, bool exclusive) =>
        AcquireAsync($"pmo:contest-lifecycle:{contestId}", exclusive ? "Exclusive" : "Shared");

    public async Task LockGroupsAsync(IEnumerable<int> groupIds)
    {
        foreach (var id in groupIds.Distinct().Order())
            await AcquireAsync($"pmo:group:{id}", "Exclusive");
    }

    public async Task LockAsync(IEnumerable<int> studentIds, IEnumerable<int> problemIds)
    {
        foreach (var id in studentIds.Distinct().Order())
            await AcquireAsync($"pmo:student-stats:{id}", "Exclusive");
        foreach (var id in problemIds.Distinct().Order())
            await AcquireAsync($"pmo:problem-stats:{id}", "Exclusive");
    }

    private async Task AcquireAsync(string resource, string mode)
    {
        EnsureTransaction();
        var timeout = LockTimeoutMilliseconds;
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = {mode}, @LockOwner = 'Transaction', @LockTimeout = {timeout};
IF @result < 0 THROW 51000, 'Could not acquire a statistics lock.', 1;");
        }
        catch (SqlException ex) when (ex.Number == 51000)
        {
            throw Busy();
        }
    }

    public static AppException Busy() =>
        new("SERVER_BUSY",
            "The server is busy with another change to the same results. Please try again.",
            StatusCodes.Status503ServiceUnavailable)
        {
            RetryAfterSeconds = 1
        };

    private void EnsureTransaction()
    {
        if (db.Database.CurrentTransaction == null)
            throw new InvalidOperationException("Statistics locks and counter updates must run inside the transaction of the change.");
    }
}
