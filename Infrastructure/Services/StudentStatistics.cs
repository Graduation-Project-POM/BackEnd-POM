using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO2.Core.Entities;

namespace MIO.Infrastructure.Services;

/// <summary>Live solved counts of one student: the two sources, kept apart (REQ-09, D-14).</summary>
public sealed record SolvedBreakdown(int BankSolved, int ContestSolved);

/// <summary>
/// Grades of one student's graded contest submissions (owner decision 2026-12-09): the same
/// submissions whose grades make up TotalPoints, each against its problem's maximum points.
/// </summary>
public sealed record GradeSummary(int GradedCount, int EarnedPoints, int MaxPoints)
{
    /// <summary>Earned / maximum in percent, one decimal, half away from zero; null without graded work.</summary>
    public decimal? AveragePercent => GradedCount == 0 || MaxPoints <= 0
        ? null
        : Math.Round(100m * EarnedPoints / MaxPoints, 1, MidpointRounding.AwayFromZero);
}

/// <summary>
/// The single definition of every student and problem statistic (Phase 6, P6-D01..D15).
/// Counted per problem id: every version of a problem is a problem of its own.
///
///  Bank Solved     distinct problems with at least one published Problem Bank solution.
///                  Drafts never count.
///  Contest Solved  distinct problems with at least one contest submission (graded or not,
///                  a zero grade included) in a contest that is not cancelled. Archived
///                  contests, problems removed from the contest later, soft-deleted problems
///                  and students who left the group or were deactivated all keep counting.
///                  The contest submission's IsPublished flag plays no part.
///  Total Unique    the union of both problem sets (stored in Students.ProblemSolved).
///  TotalPoints     sum of the grades of graded contest submissions in contests that are not
///                  cancelled (stored in Students.TotalPoints). Bank work never adds points.
///  SolvedCount     per problem: distinct students with a qualifying bank solution or contest
///                  submission (stored in Problems.SolvedCount).
///  Rank            1 + the number of students in the ranking pool with more TotalPoints
///                  (competition ranking 1, 2, 2, 4); none outside the pool.
///
/// The legacy columns Students.Score and ContestStudents.ProblemSolved/Score are kept but no
/// longer written or read as results.
///
/// Writes: every change that can move a stored counter takes the statistics locks of the
/// affected students and problems (after its other locks, in ascending id order), makes its
/// business change and recomputes the counters from the source rows in the same transaction.
/// </summary>
public class StudentStatistics(AppDbContext db, IConfiguration? configuration = null)
{
    public const int DefaultLockTimeoutMilliseconds = 15000;

    private int LockTimeoutMilliseconds =>
        configuration?.GetValue<int?>("Statistics:LockTimeoutMilliseconds") ?? DefaultLockTimeoutMilliseconds;

    // ── Definitions ──────────────────────────────────────────────────────────

    /// <summary>Problem Bank solutions that count: published ones.</summary>
    public static IQueryable<ProblemBankSubmission> QualifyingBank(AppDbContext db) =>
        db.ProblemBankSubmissions.Where(b => b.IsPublished);

    /// <summary>Contest submissions that count: those of contests that are not cancelled.</summary>
    public static IQueryable<ProblemStudent> QualifyingContest(AppDbContext db) =>
        db.ProblemStudents.Where(ps => ps.Contest.Status != ContestStatus.Cancelled);

    /// <summary>Graded contest submissions that bring points.</summary>
    public static IQueryable<ProblemStudent> QualifyingGraded(AppDbContext db) =>
        QualifyingContest(db).Where(ps => ps.Score != null);

    /// <summary>
    /// The global ranking pool (P6-D05): accounts that are students now, accepted, active and
    /// past e-mail verification (or exempt) — the same conditions that let a student sign in.
    /// </summary>
    public static IQueryable<Student> RankingPool(AppDbContext db) =>
        db.Students.Where(s =>
            s.IsAccepted &&
            s.User.RoleID == Role.Student &&
            s.User.IsActive &&
            (s.User.EmailVerifiedAt != null || s.User.EmailVerificationExempt));

    // ── Reading ──────────────────────────────────────────────────────────────

    /// <summary>Bank Solved and Contest Solved of several students: two grouped queries.</summary>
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

    /// <summary>
    /// Average grade of several students in one grouped query. Only graded contest submissions
    /// in contests that are not cancelled count (<see cref="QualifyingGraded"/>); bank work and
    /// ungraded submissions never do. There is one submission per student, problem and contest
    /// (a resubmission updates it), and every graded one counts — also the same problem graded
    /// in several contests — exactly as for TotalPoints. Each is measured against its problem's
    /// maximum points, which cannot change once a submission is graded (BR-14). Soft-deleted
    /// problems and archived contests keep counting (P6-D02, P6-D15).
    /// </summary>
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

    /// <summary>
    /// Global rank of each given student from the stored TotalPoints; null for a student
    /// outside the ranking pool. At most two queries whatever the number of students.
    /// </summary>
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

        // Several different totals: read the totals above the lowest one once and count in memory.
        var lowest = thresholds.Min();
        var above = await pool.Where(s => s.TotalPoints > lowest).Select(s => s.TotalPoints).ToListAsync();
        above.Sort();
        foreach (var r in ranked)
            result[r.Id] = above.Count - UpperBound(above, r.TotalPoints) + 1;
        return result;
    }

    // Index of the first element greater than value in a sorted list.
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

    /// <summary>
    /// Group-scoped solved count (P6-D08): distinct problems each member submitted to in the
    /// contests currently assigned to the group that are not cancelled. Bank work is not
    /// counted. One grouped query.
    /// </summary>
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

    // ── Writing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Recomputes Students.ProblemSolved and Students.TotalPoints of the given students from
    /// the source rows in one set-based statement. Call inside the transaction of the change,
    /// after <see cref="LockAsync"/>.
    /// </summary>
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

    /// <summary>Recomputes Problems.SolvedCount of the given problems in one set-based statement.</summary>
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

    /// <summary>Recomputes the stored counters of the given students and problems.</summary>
    public async Task RecomputeAsync(IReadOnlyCollection<int> studentIds, IReadOnlyCollection<int> problemIds)
    {
        await RecomputeStudentsAsync(studentIds);
        await RecomputeProblemsAsync(problemIds);
    }

    // ── Locks ────────────────────────────────────────────────────────────────
    //
    // Global order (see STATISTICS_AND_COUNTERS_DESIGN.md):
    //   account → contest participation → bank submissions → uploads (+ user row)
    //   → contest lifecycle → group (ascending id) → student statistics (ascending id)
    //   → problem statistics (ascending id).
    // Every lock is owned by the current transaction and released when it ends. All
    // application locks of an operation are taken before its first business write.

    /// <summary>
    /// Serializes a contest's cancellation (exclusive) against submitting, withdrawing and
    /// grading in it (shared), so a submission either commits before the cancellation or
    /// sees the contest cancelled. Phase 7 (BUG-09 R3/R4): editing a contest and linking it to
    /// a group take it exclusively too, so the contest's state and group are read and changed
    /// by one writer at a time.
    /// </summary>
    public Task LockContestAsync(int contestId, bool exclusive) =>
        AcquireAsync($"pmo:contest-lifecycle:{contestId}", exclusive ? "Exclusive" : "Shared");

    /// <summary>
    /// Phase 7 (BUG-09 R2/R3): serializes changes to a group's members, its contests and its
    /// archived state, so membership and contest links are checked and written by one writer
    /// at a time (no duplicate link, no contest in two groups, nothing added to a group that is
    /// being archived). Several groups are locked in ascending id order.
    /// </summary>
    public async Task LockGroupsAsync(IEnumerable<int> groupIds)
    {
        foreach (var id in groupIds.Distinct().Order())
            await AcquireAsync($"pmo:group:{id}", "Exclusive");
    }

    /// <summary>Takes the statistics locks of the given students, then problems, in ascending id order.</summary>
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
