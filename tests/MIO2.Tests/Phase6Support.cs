using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Test-only reference calculation of the Phase 6 statistics (§37). It reads the raw tables
/// with plain SQL and applies the approved rules with LINQ-to-objects; it shares no code with
/// the production StudentStatistics service, so a mistake in that service shows up here.
/// </summary>
public sealed class StatisticsOracle
{
    public sealed record ContestRow(int Id, int Status, bool IsDeleted, DateTime StartAt, DateTime? CancelledAt);
    public sealed record SubmissionRow(int Id, int ContestId, int ProblemId, int StudentId, int? Score);
    public sealed record BankRow(int ProblemId, int StudentId, bool IsPublished);
    public sealed record StudentRow(int Id, int StoredSolved, int StoredPoints, bool Accepted, int Role, bool Active, bool Verified, bool Exempt);

    public List<ContestRow> Contests { get; } = [];
    public List<SubmissionRow> Submissions { get; } = [];
    public List<BankRow> Bank { get; } = [];
    public Dictionary<int, StudentRow> Students { get; } = [];
    public Dictionary<int, int> StoredSolvedCount { get; } = [];
    public List<(int GroupId, int ContestId)> GroupContests { get; } = [];
    public List<(int GroupId, int StudentId)> GroupStudents { get; } = [];

    private const int Cancelled = 4;   // checked against the enum below, not taken from it

    public static async Task<StatisticsOracle> LoadAsync(string connectionString)
    {
        Assert.Equal(Cancelled, (int)ContestStatus.Cancelled);
        var oracle = new StatisticsOracle();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        async Task ReadAsync(string sql, Action<SqlDataReader> row)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) row(reader);
        }

        await ReadAsync("SELECT Id, Status, IsDeleted, StartAt, CancelledAt FROM Contests", r =>
            oracle.Contests.Add(new ContestRow(r.GetInt32(0), r.GetInt32(1), r.GetBoolean(2), r.GetDateTime(3), r.IsDBNull(4) ? null : r.GetDateTime(4))));
        await ReadAsync("SELECT Id, ContestId, ProblemId, StudentId, Score FROM ProblemStudents", r =>
            oracle.Submissions.Add(new SubmissionRow(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetInt32(4))));
        await ReadAsync("SELECT ProblemId, StudentId, IsPublished FROM ProblemBankSubmissions", r =>
            oracle.Bank.Add(new BankRow(r.GetInt32(0), r.GetInt32(1), r.GetBoolean(2))));
        await ReadAsync(
            "SELECT s.Id, s.ProblemSolved, s.TotalPoints, s.IsAccepted, u.RoleID, u.IsActive, " +
            "CASE WHEN u.EmailVerifiedAt IS NULL THEN 0 ELSE 1 END, u.EmailVerificationExempt " +
            "FROM Students s JOIN Users u ON u.Id = s.UserId", r =>
            oracle.Students[r.GetInt32(0)] = new StudentRow(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetBoolean(3),
                r.GetInt32(4), r.GetBoolean(5), r.GetInt32(6) == 1, r.GetBoolean(7)));
        await ReadAsync("SELECT ID, SolvedCount FROM Problems", r => oracle.StoredSolvedCount[r.GetInt32(0)] = r.GetInt32(1));
        await ReadAsync("SELECT GroupId, ContestId FROM GroupContests", r => oracle.GroupContests.Add((r.GetInt32(0), r.GetInt32(1))));
        await ReadAsync("SELECT GroupId, StudentId FROM GroupStudents", r => oracle.GroupStudents.Add((r.GetInt32(0), r.GetInt32(1))));
        return oracle;
    }

    private HashSet<int> CancelledContests => Contests.Where(c => c.Status == Cancelled).Select(c => c.Id).ToHashSet();

    private IEnumerable<SubmissionRow> Counting => Submissions.Where(s => !CancelledContests.Contains(s.ContestId));

    public HashSet<int> BankSet(int studentId) =>
        Bank.Where(b => b.StudentId == studentId && b.IsPublished).Select(b => b.ProblemId).ToHashSet();

    public HashSet<int> ContestSet(int studentId) =>
        Counting.Where(s => s.StudentId == studentId).Select(s => s.ProblemId).ToHashSet();

    public int BankSolved(int studentId) => BankSet(studentId).Count;
    public int ContestSolved(int studentId) => ContestSet(studentId).Count;
    public int TotalSolved(int studentId) => BankSet(studentId).Union(ContestSet(studentId)).Count();

    public int TotalPoints(int studentId) =>
        Counting.Where(s => s.StudentId == studentId && s.Score != null).Sum(s => s.Score!.Value);

    public int SolvedCount(int problemId) =>
        Bank.Where(b => b.ProblemId == problemId && b.IsPublished).Select(b => b.StudentId)
            .Union(Counting.Where(s => s.ProblemId == problemId).Select(s => s.StudentId))
            .Distinct().Count();

    public int GroupSolved(int groupId, int studentId)
    {
        var contests = GroupContests.Where(g => g.GroupId == groupId).Select(g => g.ContestId).ToHashSet();
        return Counting.Where(s => s.StudentId == studentId && contests.Contains(s.ContestId)).Select(s => s.ProblemId).Distinct().Count();
    }

    public bool Ranked(int studentId) =>
        Students.TryGetValue(studentId, out var s) &&
        s.Accepted && s.Role == (int)Role.Student && s.Active && (s.Verified || s.Exempt);

    public int? Rank(int studentId)
    {
        if (!Ranked(studentId)) return null;
        var mine = Students[studentId].StoredPoints;
        return Students.Values.Count(s => Ranked(s.Id) && s.StoredPoints > mine) + 1;
    }

    /// <summary>Stored counters of the given students and problems equal fresh values from source rows.</summary>
    public void AssertStoredCounters(IEnumerable<int> studentIds, IEnumerable<int> problemIds, string context = "")
    {
        foreach (var id in studentIds.Distinct())
        {
            Assert.True(TotalSolved(id) == Students[id].StoredSolved, $"{context} student {id}: ProblemSolved stored {Students[id].StoredSolved}, expected {TotalSolved(id)}");
            Assert.True(TotalPoints(id) == Students[id].StoredPoints, $"{context} student {id}: TotalPoints stored {Students[id].StoredPoints}, expected {TotalPoints(id)}");
        }
        foreach (var id in problemIds.Distinct())
        {
            var stored = StoredSolvedCount.GetValueOrDefault(id, -1);
            if (stored == -1) continue;   // removed problem
            Assert.True(SolvedCount(id) == stored, $"{context} problem {id}: SolvedCount stored {stored}, expected {SolvedCount(id)}");
        }
    }

    /// <summary>Every stored counter of the database equals the fresh value.</summary>
    public void AssertAllStoredCounters(string context = "") =>
        AssertStoredCounters(Students.Keys, StoredSolvedCount.Keys, context);
}

/// <summary>Shared setup and API helpers of the Phase 6 tests.</summary>
public static class P6
{
    public static Task<T> Db<T>(PmoApiFactory factory, Func<AppDbContext, Task<T>> action) => DbCore(factory, action);

    private static async Task<T> DbCore<T>(PmoApiFactory factory, Func<AppDbContext, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public static Task<StatisticsOracle> OracleAsync(PmoApiFactory factory) =>
        StatisticsOracle.LoadAsync(factory.Database.ConnectionString);

    /// <summary>A running contest (started an hour ago, ends in an hour) of a new group.</summary>
    public static Task<TestContest> RunningContestAsync(TestData data, TestUser trainer, params TestUser[] students) =>
        data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, null, students);

    /// <summary>Links further problems to a contest (directly, as setup).</summary>
    public static Task AddProblemsAsync(PmoApiFactory factory, int contestId, params int[] problemIds) => Db(factory, async db =>
    {
        var contest = await db.Contests.Include(c => c.Problems).SingleAsync(c => c.Id == contestId);
        foreach (var id in problemIds)
            contest.Problems.Add(await db.Problems.SingleAsync(p => p.ID == id));
        return await db.SaveChangesAsync();
    });

    /// <summary>Links an existing contest to an existing group as well (directly, as setup).</summary>
    public static Task LinkToGroupAsync(PmoApiFactory factory, int contestId, int groupId) => Db(factory, async db =>
    {
        db.GroupContests.Add(new GroupContest { GroupId = groupId, ContestId = contestId, AddDate = DateOnly.FromDateTime(factory.Clock.UtcNow) });
        return await db.SaveChangesAsync();
    });

    public static Task SetContestAsync(PmoApiFactory factory, int contestId, Action<Contest> change) => Db(factory, async db =>
    {
        var contest = await db.Contests.SingleAsync(c => c.Id == contestId);
        change(contest);
        return await db.SaveChangesAsync();
    });

    /// <summary>Moves a contest's end into the past so it can be graded.</summary>
    public static Task EndAsync(PmoApiFactory factory, int contestId) =>
        SetContestAsync(factory, contestId, c => c.EndAt = factory.Clock.UtcNow.AddMinutes(-1));

    public static async Task<int> SubmitAsync(HttpClient student, int problemId, int contestId, string text = "answer")
    {
        var response = await student.PostAsJsonAsync($"/api/Problems/{problemId}/submit", new { solutionText = text, contestId });
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"submit: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.ReadJsonAsync()).GetProperty("submissionId").GetInt32();
    }

    public static async Task<int> BankSubmitAsync(HttpClient student, int problemId, bool draft = false, string text = "bank answer")
    {
        var response = await student.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = text, saveAsDraft = draft });
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"bank-submit: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.ReadJsonAsync()).GetProperty("id").GetInt32();
    }

    public static async Task GradeAsync(HttpClient grader, int submissionId, int grade)
    {
        var response = await grader.PutAsJsonAsync($"/api/Problems/submissions/{submissionId}/grade", new { grade, feedback = "ok" });
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"grade: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    public static async Task CancelAsync(HttpClient manager, int contestId)
    {
        var response = await manager.PostAsync($"/Contest/{contestId}/cancel", null);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"cancel: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    public static async Task<JsonElement> GetJsonAsync(HttpClient client, string route)
    {
        var response = await client.GetAsync(route);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.ReadJsonAsync();
    }

    public static int? IntOrNull(JsonElement element, string name) =>
        element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : element.GetProperty(name).GetInt32();

    /// <summary>A problem's stored SolvedCount.</summary>
    public static Task<int> SolvedCountAsync(PmoApiFactory factory, int problemId) =>
        Db(factory, db => db.Problems.Where(p => p.ID == problemId).Select(p => p.SolvedCount).SingleAsync());

    /// <summary>A student's stored counters.</summary>
    public static Task<(int Solved, int Points)> StoredAsync(PmoApiFactory factory, int studentId) =>
        Db(factory, async db => await db.Students.Where(s => s.Id == studentId)
            .Select(s => new ValueTuple<int, int>(s.ProblemSolved, s.TotalPoints)).SingleAsync());
}
