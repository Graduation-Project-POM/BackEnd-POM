using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Throws once, at a chosen point, inside the application's own database work: the n-th
/// command matching a predicate, or the next transaction commit. Also counts commands.
/// </summary>
public sealed class FaultInterceptor : DbCommandInterceptor, IDbTransactionInterceptor
{
    private readonly object _gate = new();
    private Func<string, bool>? _command;
    private int _skip;
    private bool _commit;

    public int Commands;
    public bool Fired { get; private set; }

    public void FailCommand(Func<string, bool> match, int skip = 0)
    {
        lock (_gate) { _command = match; _skip = skip; _commit = false; Fired = false; }
    }

    public void FailNextCommit()
    {
        lock (_gate) { _command = null; _commit = true; Fired = false; }
    }

    public void Disarm()
    {
        lock (_gate) { _command = null; _commit = false; }
    }

    private void Check(DbCommand command)
    {
        Interlocked.Increment(ref Commands);
        lock (_gate)
        {
            if (_command == null) return;
            // The text and the parameter values (lock resources are parameters).
            var text = command.CommandText + "\n--params: " +
                       string.Join(" | ", command.Parameters.Cast<DbParameter>().Select(p => Convert.ToString(p.Value)));
            if (!_command(text)) return;
            if (_skip-- > 0) return;
            _command = null;
            Fired = true;
        }
        throw new InvalidOperationException("injected failure");
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r) { Check(c); return r; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken t = default) { Check(c); return ValueTask.FromResult(r); }
    public override InterceptionResult<int> NonQueryExecuting(DbCommand c, CommandEventData e, InterceptionResult<int> r) { Check(c); return r; }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<int> r, CancellationToken t = default) { Check(c); return ValueTask.FromResult(r); }
    public override InterceptionResult<object> ScalarExecuting(DbCommand c, CommandEventData e, InterceptionResult<object> r) { Check(c); return r; }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<object> r, CancellationToken t = default) { Check(c); return ValueTask.FromResult(r); }

    private void CheckCommit()
    {
        lock (_gate)
        {
            if (!_commit) return;
            _commit = false;
            Fired = true;
        }
        throw new InvalidOperationException("injected commit failure");
    }

    public InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) { CheckCommit(); return result; }
    public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) { CheckCommit(); return ValueTask.FromResult(result); }
}

public sealed class FaultHost : IAsyncLifetime
{
    private sealed class Factory : PmoApiFactory
    {
        public FaultInterceptor Interceptor { get; } = new();

        protected override void ConfigureExtraServices(IServiceCollection services) =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(Interceptor));
    }

    private readonly Factory _factory = new();
    public PmoApiFactory Api => _factory;
    public FaultInterceptor Faults => _factory.Interceptor;
    public TestData Data { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        TestDatabase.EnsureSafe(_factory.Database.ConnectionString);
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        Data = new TestData(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        _factory.Database.Drop();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Phase 6 (§26): a failure at any point of a statistics-changing write leaves the business
/// row and every counter as they were, holds no lock afterwards, and the next attempt works.
/// </summary>
public class Phase6FailureInjectionTests(FaultHost host, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<FaultHost>
{
    private PmoApiFactory F => host.Api;
    private FaultInterceptor Faults => host.Faults;
    private TestData Data => host.Data;

    // Command-text predicates for the failure points.
    private static bool LockStudent(string sql) => sql.Contains("sp_getapplock") && sql.Contains("pmo:student-stats:");
    private static bool LockContest(string sql) => sql.Contains("sp_getapplock") && sql.Contains("pmo:contest-lifecycle:");
    private static bool InsertBank(string sql) => sql.Contains("INSERT INTO [ProblemBankSubmissions]");
    private static bool InsertSubmission(string sql) => sql.Contains("INSERT INTO [ProblemStudents]");
    private static bool StudentRecompute(string sql) => Regex.IsMatch(sql, @"UPDATE \[\w+\]\s+SET \[\w+\]\.\[(ProblemSolved|TotalPoints)\]");
    private static bool ProblemRecompute(string sql) => Regex.IsMatch(sql, @"UPDATE \[\w+\]\s+SET \[\w+\]\.\[SolvedCount\]");

    public static TheoryData<string> Points => new() { "lock", "before-write", "write", "student-recompute", "problem-recompute", "commit" };

    private void Arm(string point, Func<string, bool> write)
    {
        switch (point)
        {
            case "lock": Faults.FailCommand(LockStudent); break;
            case "before-write": Faults.FailCommand(sql => sql.Contains("SELECT") && sql.Contains("[ProblemBankSubmissions]") && sql.Contains("COUNT")); break;
            case "write": Faults.FailCommand(write); break;
            case "student-recompute": Faults.FailCommand(StudentRecompute); break;
            case "problem-recompute": Faults.FailCommand(ProblemRecompute); break;
            case "commit": Faults.FailNextCommit(); break;
        }
    }

    private async Task AssertCleanAsync(string context)
    {
        (await P6.OracleAsync(F)).AssertAllStoredCounters(context);
        await using var connection = new SqlConnection(F.Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID()";
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
    }

    private static async Task AssertServerErrorAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("injected", body);       // no internal detail leaves the server
        Assert.DoesNotContain("sp_getapplock", body);
    }

    [Theory]
    [MemberData(nameof(Points))]
    public async Task Bank_submission(string point)
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var user = await Data.CreateUserAsync(Role.Student);
        var student = await Data.ClientForAsync(user);
        var problem = await Data.CreateProblemAsync(trainer);
        await P6.BankSubmitAsync(await Data.ClientForAsync(await Data.CreateUserAsync(Role.Student)), problem);   // an existing count to keep

        Arm(point, InsertBank);
        var response = await student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "x" });
        Faults.Disarm();
        Assert.True(Faults.Fired, point);
        await AssertServerErrorAsync(response);
        Assert.Equal(0, await P6.Db(F, db => db.ProblemBankSubmissions.CountAsync(b => b.StudentId == user.StudentId)));
        Assert.Equal(1, await P6.SolvedCountAsync(F, problem));
        await AssertCleanAsync($"bank {point}");

        await P6.BankSubmitAsync(student, problem);
        Assert.Equal(2, await P6.SolvedCountAsync(F, problem));
        await AssertCleanAsync($"bank {point} retry");
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("write")]
    [InlineData("student-recompute")]
    [InlineData("problem-recompute")]
    [InlineData("commit")]
    public async Task Bank_visibility_and_deletion(string point)
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var user = await Data.CreateUserAsync(Role.Student);
        var student = await Data.ClientForAsync(user);
        var problem = await Data.CreateProblemAsync(trainer);
        var id = await P6.BankSubmitAsync(student, problem);

        Arm(point, sql => sql.Contains("UPDATE [ProblemBankSubmissions]"));
        var hide = await student.PatchAsJsonAsync($"/api/Problems/bank-submissions/{id}/visibility", new { isPublished = false });
        Faults.Disarm();
        Assert.True(Faults.Fired, point);
        await AssertServerErrorAsync(hide);
        Assert.True(await P6.Db(F, db => db.ProblemBankSubmissions.Where(b => b.Id == id).Select(b => b.IsPublished).SingleAsync()));
        Assert.Equal(1, await P6.SolvedCountAsync(F, problem));
        await AssertCleanAsync($"hide {point}");

        Arm(point, sql => sql.Contains("DELETE FROM [ProblemBankSubmissions]"));
        var delete = await student.DeleteAsync($"/api/Problems/bank-submissions/{id}");
        Faults.Disarm();
        Assert.True(Faults.Fired, point);
        await AssertServerErrorAsync(delete);
        Assert.Equal(1, await P6.Db(F, db => db.ProblemBankSubmissions.CountAsync(b => b.Id == id)));
        await AssertCleanAsync($"delete {point}");

        Assert.Equal(HttpStatusCode.NoContent, (await student.DeleteAsync($"/api/Problems/bank-submissions/{id}")).StatusCode);
        Assert.Equal(0, await P6.SolvedCountAsync(F, problem));
        await AssertCleanAsync($"delete {point} retry");
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("write")]
    [InlineData("student-recompute")]
    [InlineData("problem-recompute")]
    [InlineData("commit")]
    public async Task Contest_submission_and_withdrawal(string point)
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var user = await Data.CreateUserAsync(Role.Student);
        var student = await Data.ClientForAsync(user);
        var contest = await P6.RunningContestAsync(Data, trainer, user);

        Arm(point, InsertSubmission);
        var submit = await student.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", new { solutionText = "x", contestId = contest.ContestId });
        Faults.Disarm();
        Assert.True(Faults.Fired, point);
        await AssertServerErrorAsync(submit);
        Assert.Equal(0, await P6.Db(F, db => db.ProblemStudents.CountAsync(s => s.ContestId == contest.ContestId)));
        await AssertCleanAsync($"submit {point}");

        var id = await P6.SubmitAsync(student, contest.ProblemId, contest.ContestId);
        Arm(point, sql => sql.Contains("DELETE FROM [ProblemStudents]"));
        var withdraw = await student.DeleteAsync($"/api/Problems/submissions/{id}");
        Faults.Disarm();
        Assert.True(Faults.Fired, point);
        await AssertServerErrorAsync(withdraw);
        Assert.Equal(1, await P6.Db(F, db => db.ProblemStudents.CountAsync(s => s.Id == id)));
        Assert.Equal(1, await P6.SolvedCountAsync(F, contest.ProblemId));
        await AssertCleanAsync($"withdraw {point}");
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("write")]
    [InlineData("student-recompute")]
    [InlineData("commit")]
    public async Task Grading(string point)
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var user = await Data.CreateUserAsync(Role.Student);
        var contest = await P6.RunningContestAsync(Data, trainerUser, user);
        var id = await P6.SubmitAsync(await Data.ClientForAsync(user), contest.ProblemId, contest.ContestId);
        await P6.EndAsync(F, contest.ContestId);
        var trainer = await Data.ClientForAsync(trainerUser);
        await P6.GradeAsync(trainer, id, 4);

        Arm(point, sql => sql.Contains("UPDATE [ProblemStudents]"));
        var regrade = await trainer.PutAsJsonAsync($"/api/Problems/submissions/{id}/grade", new { grade = 9 });
        Faults.Disarm();
        Assert.True(Faults.Fired, point);
        await AssertServerErrorAsync(regrade);
        Assert.Equal(4, await P6.Db(F, db => db.ProblemStudents.Where(s => s.Id == id).Select(s => s.Score).SingleAsync()));
        Assert.Equal(4, (await P6.StoredAsync(F, user.StudentId!.Value)).Points);
        await AssertCleanAsync($"grade {point}");

        await P6.GradeAsync(trainer, id, 9);
        Assert.Equal(9, (await P6.StoredAsync(F, user.StudentId!.Value)).Points);
    }

    [Theory]
    [InlineData("contest-lock")]
    [InlineData("lock")]
    [InlineData("write")]
    [InlineData("student-recompute")]
    [InlineData("problem-recompute")]
    [InlineData("commit")]
    public async Task Cancellation(string point)
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var users = new[] { await Data.CreateUserAsync(Role.Student), await Data.CreateUserAsync(Role.Student) };
        var contest = await P6.RunningContestAsync(Data, trainerUser, users);
        foreach (var u in users)
            await P6.SubmitAsync(await Data.ClientForAsync(u), contest.ProblemId, contest.ContestId);
        var trainer = await Data.ClientForAsync(trainerUser);

        if (point == "contest-lock") Faults.FailCommand(LockContest);
        else Arm(point, sql => sql.Contains("UPDATE [Contests]"));
        var cancel = await trainer.PostAsync($"/Contest/{contest.ContestId}/cancel", null);
        Faults.Disarm();
        Assert.True(Faults.Fired, point);
        await AssertServerErrorAsync(cancel);
        var row = await P6.Db(F, db => db.Contests.AsNoTracking().SingleAsync(c => c.Id == contest.ContestId));
        Assert.NotEqual(ContestStatus.Cancelled, row.Status);
        Assert.Null(row.CancelledAt);
        Assert.Equal(2, await P6.SolvedCountAsync(F, contest.ProblemId));
        await AssertCleanAsync($"cancel {point}");

        await P6.CancelAsync(trainer, contest.ContestId);
        Assert.Equal(0, await P6.SolvedCountAsync(F, contest.ProblemId));
        await AssertCleanAsync($"cancel {point} retry");
    }

    [Fact]
    public async Task Problem_deletion_rolls_back_as_a_whole()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var problem = await Data.CreateProblemAsync(trainerUser);
        var trainer = await Data.ClientForAsync(trainerUser);

        Faults.FailNextCommit();
        var response = await trainer.DeleteAsync($"/api/Problems/{problem}");
        Faults.Disarm();
        Assert.True(Faults.Fired);
        await AssertServerErrorAsync(response);
        Assert.Equal(1, await P6.Db(F, db => db.Problems.CountAsync(p => p.ID == problem)));
        await AssertCleanAsync("problem delete");
        Assert.True((await trainer.DeleteAsync($"/api/Problems/{problem}")).IsSuccessStatusCode);
    }

    // ── Query counts (§25): statistics are batched, not one query per student ─────

    [Fact]
    public async Task Statistics_for_a_list_take_a_fixed_number_of_queries_whatever_its_size()
    {
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var problem = await Data.CreateProblemAsync(trainer);
        var ids = new List<int>();
        for (var i = 0; i < 25; i++)
        {
            var u = await Data.CreateUserAsync(Role.Student);
            ids.Add(u.StudentId!.Value);
            if (i % 2 == 0) await P6.BankSubmitAsync(await Data.ClientForAsync(u), problem);
        }

        async Task<int> CountAsync(Func<Task<HttpResponseMessage>> request)
        {
            await request();   // warm-up (sign-in checks, plan cache)
            var before = Volatile.Read(ref Faults.Commands);
            var response = await request();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return Volatile.Read(ref Faults.Commands) - before;
        }

        var one = await CountAsync(() => admin.PostAsJsonAsync("/Student/batch", new { ids = ids.Take(1).ToArray() }));
        var two = await CountAsync(() => admin.PostAsJsonAsync("/Student/batch", new { ids = ids.Take(2).ToArray() }));
        var many = await CountAsync(() => admin.PostAsJsonAsync("/Student/batch", new { ids = ids.ToArray() }));
        var single = await CountAsync(() => admin.GetAsync($"/Student/{ids[0]}"));
        Assert.True(many == two, $"batch of 2: {two} commands, batch of 25: {many}");
        Assert.True(one <= two, $"batch of 1: {one}, batch of 2: {two}");
        Assert.True(many <= single + 4, $"single: {single}, batch of 25: {many}");
        output.WriteLine($"SQL commands per request: single={single} batch1={one} batch2={two} batch25={many}");
    }
}
