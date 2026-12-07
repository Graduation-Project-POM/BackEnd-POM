using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Maintenance;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// One disposable database for the Phase 6 races, with READ_COMMITTED_SNAPSHOT on like
/// PMO_Dev (the shared test database has it off, so both modes are exercised). Every write in
/// it goes through the API, so after each race every stored counter of the whole database
/// must equal a fresh recomputation by the independent oracle.
/// </summary>
public sealed class RaceHost : IAsyncLifetime
{
    public PmoApiFactory Factory { get; } = new();
    public TestData Data { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        TestDatabase.EnsureSafe(Factory.Database.ConnectionString);
        using (var scope = Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        SqlConnection.ClearAllPools();
        await using (var master = new SqlConnection($@"Server={TestDatabase.Server};Database=master;Trusted_Connection=True;TrustServerCertificate=True"))
        {
            await master.OpenAsync();
            await using var command = master.CreateCommand();
            command.CommandText = $"ALTER DATABASE [{Factory.Database.Name}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE";
            await command.ExecuteNonQueryAsync();
        }
        Data = new TestData(Factory);
    }

    public Task DisposeAsync()
    {
        Factory.Dispose();
        Factory.Database.Drop();
        return Task.CompletedTask;
    }
}

public class Phase6ConcurrencyTests(RaceHost host) : IClassFixture<RaceHost>
{
    private const int Repetitions = 50;

    private PmoApiFactory F => host.Factory;
    private TestData Data => host.Data;

    private static readonly HttpStatusCode[] NoServerError = [];

    /// <summary>Starts every operation at the same moment and waits for all of them.</summary>
    private static async Task<HttpResponseMessage[]> RaceAsync(params Func<Task<HttpResponseMessage>>[] operations)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = operations.Select(op => Task.Run(async () => { await gate.Task; return await op(); })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    private static async Task AssertAllowedAsync(HttpResponseMessage response, string what, params HttpStatusCode[] allowed)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(allowed.Contains(response.StatusCode), $"{what}: unexpected {(int)response.StatusCode} {body}");
    }

    /// <summary>After each race: every stored counter is fresh and no application lock is left.</summary>
    private async Task AssertConsistentAsync(string context)
    {
        (await P6.OracleAsync(F)).AssertAllStoredCounters(context);
        await using var connection = new SqlConnection(F.Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID()";
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
    }

    private async Task<HttpClient> AdminAsync() => await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));

    // 1. Two bank submissions for the same student and problem.
    [Fact]
    public async Task Race01_two_bank_submissions_same_student_and_problem()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var student = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Student));
        for (var i = 0; i < Repetitions; i++)
        {
            var problem = await Data.CreateProblemAsync(trainer);
            var r = await RaceAsync(
                () => student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "a" }),
                () => student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "b" }));
            foreach (var x in r) await AssertAllowedAsync(x, "bank-submit", HttpStatusCode.OK, HttpStatusCode.Conflict);
            Assert.Equal(1, await P6.SolvedCountAsync(F, problem));
            await AssertConsistentAsync($"race01 #{i}");
        }
    }

    // 2. Bank submission and publication.  3. Publication and hiding.  4. Publication and deletion.
    [Fact]
    public async Task Race02_03_04_bank_submission_publication_hiding_and_deletion()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var student = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Student));
        for (var i = 0; i < Repetitions; i++)
        {
            var problem = await Data.CreateProblemAsync(trainer);
            var draft = await P6.BankSubmitAsync(student, problem, draft: true);
            var published = await P6.BankSubmitAsync(student, problem);

            var r = await RaceAsync(
                () => student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "new" }),
                () => student.PatchAsJsonAsync($"/api/Problems/bank-submissions/{draft}/visibility", new { isPublished = true }),
                () => student.PatchAsJsonAsync($"/api/Problems/bank-submissions/{published}/visibility", new { isPublished = false }),
                () => student.DeleteAsync($"/api/Problems/bank-submissions/{draft}"));
            await AssertAllowedAsync(r[0], "submit", HttpStatusCode.OK, HttpStatusCode.Conflict);
            await AssertAllowedAsync(r[1], "publish", HttpStatusCode.NoContent, HttpStatusCode.NotFound);
            await AssertAllowedAsync(r[2], "hide", HttpStatusCode.NoContent);
            await AssertAllowedAsync(r[3], "delete", HttpStatusCode.NoContent, HttpStatusCode.NotFound);
            await AssertConsistentAsync($"race02-04 #{i}");
        }
    }

    // 5. Two submissions affecting the same problem counter.
    [Fact]
    public async Task Race05_two_students_change_the_same_problem_counter()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var a = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Student));
        var b = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Student));
        for (var i = 0; i < Repetitions; i++)
        {
            var problem = await Data.CreateProblemAsync(trainer);
            var r = await RaceAsync(
                () => a.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "a" }),
                () => b.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "b" }));
            foreach (var x in r) await AssertAllowedAsync(x, "bank-submit", HttpStatusCode.OK);
            Assert.Equal(2, await P6.SolvedCountAsync(F, problem));   // no lost update
            await AssertConsistentAsync($"race05 #{i}");
        }
    }

    // 6. Contest submission and withdrawal.
    [Fact]
    public async Task Race06_contest_submission_and_withdrawal()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var user = await Data.CreateUserAsync(Role.Student);
        var student = await Data.ClientForAsync(user);
        for (var i = 0; i < Repetitions; i++)
        {
            var contest = await P6.RunningContestAsync(Data, trainer, user);
            var second = await Data.CreateProblemAsync(trainer, bankProblem: false);
            await P6.AddProblemsAsync(F, contest.ContestId, second);
            var existing = await P6.SubmitAsync(student, contest.ProblemId, contest.ContestId);

            var r = await RaceAsync(
                () => student.PostAsJsonAsync($"/api/Problems/{second}/submit", new { solutionText = "x", contestId = contest.ContestId }),
                () => student.DeleteAsync($"/api/Problems/submissions/{existing}"),
                () => student.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", new { solutionText = "again", contestId = contest.ContestId }));
            await AssertAllowedAsync(r[0], "submit", HttpStatusCode.OK);
            await AssertAllowedAsync(r[1], "withdraw", HttpStatusCode.NoContent, HttpStatusCode.NotFound);
            await AssertAllowedAsync(r[2], "resubmit", HttpStatusCode.OK);
            await AssertConsistentAsync($"race06 #{i}");
        }
    }

    // 7. Contest submission and cancellation (Case A / Case B).
    [Fact]
    public async Task Race07_contest_submission_and_cancellation()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var user = await Data.CreateUserAsync(Role.Student);
        var student = await Data.ClientForAsync(user);
        int caseA = 0, caseB = 0;
        for (var i = 0; i < Repetitions; i++)
        {
            var contest = await P6.RunningContestAsync(Data, trainerUser, user);
            var r = await RaceAsync(
                () => student.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", new { solutionText = "x", contestId = contest.ContestId }),
                () => trainer.PostAsync($"/Contest/{contest.ContestId}/cancel", null));
            await AssertAllowedAsync(r[1], "cancel", HttpStatusCode.OK);
            await AssertAllowedAsync(r[0], "submit", HttpStatusCode.OK, HttpStatusCode.Conflict);
            var stored = await P6.Db(F, db => db.ProblemStudents.CountAsync(ps => ps.ContestId == contest.ContestId));
            if (r[0].StatusCode == HttpStatusCode.OK) { caseA++; Assert.Equal(1, stored); }               // kept as history
            else { caseB++; Assert.Equal("CONTEST_CANCELLED", await r[0].ErrorCodeAsync()); Assert.Equal(0, stored); }
            Assert.Equal(0, await P6.SolvedCountAsync(F, contest.ProblemId));                              // either way: no contribution
            await AssertConsistentAsync($"race07 #{i}");
        }
        Assert.Equal(Repetitions, caseA + caseB);
    }

    // 8. Contest submission and grading.  9. Grading and cancellation.
    [Fact]
    public async Task Race08_09_submission_grading_and_cancellation_of_the_same_student()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var user = await Data.CreateUserAsync(Role.Student);
        var student = await Data.ClientForAsync(user);
        for (var i = 0; i < Repetitions; i++)
        {
            var ended = await P6.RunningContestAsync(Data, trainerUser, user);
            var toGrade = await P6.SubmitAsync(student, ended.ProblemId, ended.ContestId);
            await P6.EndAsync(F, ended.ContestId);
            var running = await P6.RunningContestAsync(Data, trainerUser, user);
            var second = await Data.CreateProblemAsync(trainerUser, bankProblem: false);
            await P6.AddProblemsAsync(F, running.ContestId, second);
            await P6.SubmitAsync(student, running.ProblemId, running.ContestId);

            var r = await RaceAsync(
                () => student.PostAsJsonAsync($"/api/Problems/{second}/submit", new { solutionText = "x", contestId = running.ContestId }),
                () => trainer.PutAsJsonAsync($"/api/Problems/submissions/{toGrade}/grade", new { grade = i % 50 }),
                () => trainer.PostAsync($"/Contest/{running.ContestId}/cancel", null),
                // Same contest: an ended contest cannot be cancelled, grading proceeds.
                () => trainer.PostAsync($"/Contest/{ended.ContestId}/cancel", null));
            await AssertAllowedAsync(r[0], "submit", HttpStatusCode.OK, HttpStatusCode.Conflict);
            await AssertAllowedAsync(r[1], "grade", HttpStatusCode.OK);
            await AssertAllowedAsync(r[2], "cancel", HttpStatusCode.OK);
            await AssertAllowedAsync(r[3], "cancel ended", HttpStatusCode.Forbidden);
            await AssertConsistentAsync($"race08-09 #{i}");
        }
    }

    // 10. Concurrent grading updates.
    [Fact]
    public async Task Race10_concurrent_grading_of_one_submission()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var admin = await AdminAsync();
        var user = await Data.CreateUserAsync(Role.Student);
        var student = await Data.ClientForAsync(user);
        for (var i = 0; i < Repetitions; i++)
        {
            var contest = await P6.RunningContestAsync(Data, trainerUser, user);
            var id = await P6.SubmitAsync(student, contest.ProblemId, contest.ContestId);
            await P6.EndAsync(F, contest.ContestId);
            var r = await RaceAsync(
                () => trainer.PutAsJsonAsync($"/api/Problems/submissions/{id}/grade", new { grade = 3 }),
                () => admin.PutAsJsonAsync($"/api/Problems/submissions/{id}/grade", new { grade = 8 }));
            foreach (var x in r) await AssertAllowedAsync(x, "grade", HttpStatusCode.OK);
            Assert.Contains(await P6.Db(F, db => db.ProblemStudents.Where(s => s.Id == id).Select(s => s.Score).SingleAsync()), new int?[] { 3, 8 });
            await AssertConsistentAsync($"race10 #{i}");
        }
    }

    // 11. Two cancellation requests.  12. Cancellation affecting several students and problems.
    [Fact]
    public async Task Race11_12_double_cancellation_while_several_students_submit()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var admin = await AdminAsync();
        var users = new List<TestUser>();
        for (var k = 0; k < 4; k++) users.Add(await Data.CreateUserAsync(Role.Student));
        var clients = new List<HttpClient>();
        foreach (var u in users) clients.Add(await Data.ClientForAsync(u));

        for (var i = 0; i < Repetitions; i++)
        {
            var contest = await P6.RunningContestAsync(Data, trainerUser, users.ToArray());
            var problems = new List<int> { contest.ProblemId };
            for (var k = 0; k < 2; k++) problems.Add(await Data.CreateProblemAsync(trainerUser, bankProblem: false));
            await P6.AddProblemsAsync(F, contest.ContestId, problems.Skip(1).ToArray());
            for (var k = 0; k < clients.Count; k++)
                await P6.SubmitAsync(clients[k], problems[k % 3], contest.ContestId);

            var ops = new List<Func<Task<HttpResponseMessage>>>
            {
                () => trainer.PostAsync($"/Contest/{contest.ContestId}/cancel", null),
                () => admin.PostAsync($"/Contest/{contest.ContestId}/cancel", null),
            };
            for (var k = 0; k < clients.Count; k++)
            {
                var client = clients[k]; var problem = problems[(k + 1) % 3];
                ops.Add(() => client.PostAsJsonAsync($"/api/Problems/{problem}/submit", new { solutionText = "late", contestId = contest.ContestId }));
            }
            var r = await RaceAsync(ops.ToArray());
            Assert.Equal(1, r.Take(2).Count(x => x.StatusCode == HttpStatusCode.OK));
            Assert.Equal(1, r.Take(2).Count(x => x.StatusCode == HttpStatusCode.Conflict));
            foreach (var x in r.Skip(2)) await AssertAllowedAsync(x, "submit", HttpStatusCode.OK, HttpStatusCode.Conflict);
            foreach (var p in problems) Assert.Equal(0, await P6.SolvedCountAsync(F, p));
            await AssertConsistentAsync($"race11-12 #{i}");
        }
    }

    // 13. Problem deletion and an eligible submission.
    [Fact]
    public async Task Race13_problem_deletion_and_bank_submission()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var student = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Student));
        int kept = 0, removed = 0;
        for (var i = 0; i < Repetitions; i++)
        {
            var problem = await Data.CreateProblemAsync(trainerUser);
            var r = await RaceAsync(
                () => student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "x" }),
                () => trainer.DeleteAsync($"/api/Problems/{problem}"));
            await AssertAllowedAsync(r[1], "delete", HttpStatusCode.OK, HttpStatusCode.NoContent);
            await AssertAllowedAsync(r[0], "submit", HttpStatusCode.OK, HttpStatusCode.NotFound);
            var row = await P6.Db(F, db => db.Problems.Where(p => p.ID == problem).Select(p => new { p.IsDeleted }).SingleOrDefaultAsync());
            if (r[0].StatusCode == HttpStatusCode.OK) { kept++; Assert.NotNull(row); Assert.True(row!.IsDeleted); }   // kept, soft-deleted
            else { removed++; Assert.Equal(0, await P6.Db(F, db => db.ProblemBankSubmissions.CountAsync(b => b.ProblemId == problem))); }
            await AssertConsistentAsync($"race13 #{i}");
        }
        Assert.Equal(Repetitions, kept + removed);
    }

    // 14. Account deletion and submission creation.  15. Deactivation and submission creation.
    [Fact]
    public async Task Race14_15_account_deletion_or_deactivation_and_submission()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var admin = await AdminAsync();
        for (var i = 0; i < Repetitions; i++)
        {
            var user = await Data.CreateUserAsync(Role.Student);
            var student = await Data.ClientForAsync(user);
            var problem = await Data.CreateProblemAsync(trainer);
            var deactivate = i % 2 == 1;
            var row = await P6.Db(F, db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
            var r = await RaceAsync(
                () => student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "x" }),
                deactivate
                    ? () => admin.PutAsJsonAsync($"/User/{user.UserId}", new Dictionary<string, object?>
                    {
                        ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName,
                        ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = row.ProfileImageUrl, ["isActive"] = false,
                    })
                    : () => admin.DeleteAsync($"/User/{user.UserId}"));
            await AssertAllowedAsync(r[0], "submit", HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
            await AssertAllowedAsync(r[1], deactivate ? "deactivate" : "delete", HttpStatusCode.OK, HttpStatusCode.Conflict);
            if (!deactivate && r[1].StatusCode == HttpStatusCode.OK)
                Assert.Equal(0, await P6.Db(F, db => db.ProblemBankSubmissions.CountAsync(b => b.ProblemId == problem)));
            if (!deactivate && r[0].StatusCode == HttpStatusCode.OK)
                Assert.Equal(HttpStatusCode.Conflict, r[1].StatusCode);   // history blocks deletion
            await AssertConsistentAsync($"race14-15 #{i}");
        }
    }

    // 16. Deactivation and group membership creation.  17. Role change and statistics access.
    [Fact]
    public async Task Race16_17_deactivation_membership_and_role_change_with_statistics_reads()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var admin = await AdminAsync();
        for (var i = 0; i < Repetitions; i++)
        {
            var user = await Data.CreateUserAsync(Role.Student);
            var groupId = await Data.CreateGroupAsync(trainerUser);
            var row = await P6.Db(F, db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
            var body = new Dictionary<string, object?>
            {
                ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName,
                ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = row.ProfileImageUrl,
            };
            if (i % 2 == 0) body["isActive"] = false; else body["roleID"] = (int)Role.Trainer;

            var r = await RaceAsync(
                () => admin.PutAsJsonAsync($"/User/{user.UserId}", body),
                () => trainer.PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = new[] { user.StudentId } }),
                () => admin.GetAsync($"/Student/{user.StudentId}"),
                () => admin.PostAsJsonAsync("/Student/batch", new { ids = new[] { user.StudentId } }));
            await AssertAllowedAsync(r[0], "update", HttpStatusCode.OK, HttpStatusCode.Conflict);
            await AssertAllowedAsync(r[1], "add member", HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.Conflict, HttpStatusCode.NotFound);
            await AssertAllowedAsync(r[2], "read", HttpStatusCode.OK);
            await AssertAllowedAsync(r[3], "batch", HttpStatusCode.OK);
            var read = await r[2].ReadJsonAsync();
            Assert.True(read.GetProperty("rank").ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Number);
            await AssertConsistentAsync($"race16-17 #{i}");
        }
    }

    // 18. Counter repair and concurrent writes.
    [Fact]
    public async Task Race18_counter_repair_alongside_normal_writes()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var users = new List<TestUser>();
        for (var k = 0; k < 3; k++) users.Add(await Data.CreateUserAsync(Role.Student));
        var clients = new List<HttpClient>();
        foreach (var u in users) clients.Add(await Data.ClientForAsync(u));
        var args = new[] { "--connection", F.Database.ConnectionString, "--apply", "--confirm-target", F.Database.Name, "--batch-size", "1" };

        for (var i = 0; i < Repetitions; i++)
        {
            var problem = await Data.CreateProblemAsync(trainer);
            await P6.BankSubmitAsync(clients[0], problem);
            // Wrong values the repair has to fix while other writes go on.
            var ids = users.Select(u => u.StudentId!.Value).ToList();
            await P6.Db(F, db => db.Students.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(u => u.SetProperty(s => s.ProblemSolved, 999)));
            await P6.Db(F, db => db.Problems.Where(p => p.ID == problem).ExecuteUpdateAsync(u => u.SetProperty(p => p.SolvedCount, 999)));

            var output = new StringWriter();
            var repair = Task.Run(() => CounterReconciliation.RunAsync(args, output));
            var r = await RaceAsync(
                () => clients[1].PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "x" }),
                () => clients[2].PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "y" }));
            foreach (var x in r) await AssertAllowedAsync(x, "bank-submit", HttpStatusCode.OK);
            Assert.True(await repair is CounterReconciliation.ExitOk or CounterReconciliation.ExitRepairFailed, output.ToString());
            // A repair that raced a write may report a value that changed under it; a second run settles it.
            if (await repair != CounterReconciliation.ExitOk)
                Assert.Equal(CounterReconciliation.ExitOk, await CounterReconciliation.RunAsync(args, new StringWriter()));
            await AssertConsistentAsync($"race18 #{i}");
        }
    }

    // 19. Several operations taking overlapping student and problem locks.
    [Fact]
    public async Task Race19_overlapping_student_and_problem_locks()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var a = await Data.CreateUserAsync(Role.Student);
        var b = await Data.CreateUserAsync(Role.Student);
        var ca = await Data.ClientForAsync(a);
        var cb = await Data.ClientForAsync(b);
        for (var i = 0; i < Repetitions; i++)
        {
            var p1 = await Data.CreateProblemAsync(trainerUser);
            var p2 = await Data.CreateProblemAsync(trainerUser);
            var bankDraft = await P6.BankSubmitAsync(cb, p2, draft: true);
            var contest = await P6.RunningContestAsync(Data, trainerUser, a, b);
            var c2 = await Data.CreateProblemAsync(trainerUser, bankProblem: false);
            await P6.AddProblemsAsync(F, contest.ContestId, c2);
            var subA = await P6.SubmitAsync(ca, contest.ProblemId, contest.ContestId);
            await P6.SubmitAsync(cb, c2, contest.ContestId);

            var r = await RaceAsync(
                () => ca.PostAsJsonAsync($"/api/Problems/{p1}/bank-submit", new { solutionText = "a1" }),
                () => cb.PostAsJsonAsync($"/api/Problems/{p1}/bank-submit", new { solutionText = "b1" }),
                () => ca.PostAsJsonAsync($"/api/Problems/{p2}/bank-submit", new { solutionText = "a2" }),
                () => cb.PatchAsJsonAsync($"/api/Problems/bank-submissions/{bankDraft}/visibility", new { isPublished = true }),
                () => trainer.PostAsync($"/Contest/{contest.ContestId}/cancel", null),
                () => ca.DeleteAsync($"/api/Problems/submissions/{subA}"),
                () => cb.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", new { solutionText = "b", contestId = contest.ContestId }));
            await AssertAllowedAsync(r[0], "a p1", HttpStatusCode.OK);
            await AssertAllowedAsync(r[1], "b p1", HttpStatusCode.OK);
            await AssertAllowedAsync(r[2], "a p2", HttpStatusCode.OK);
            await AssertAllowedAsync(r[3], "publish", HttpStatusCode.NoContent);
            await AssertAllowedAsync(r[4], "cancel", HttpStatusCode.OK);
            await AssertAllowedAsync(r[5], "withdraw", HttpStatusCode.NoContent, HttpStatusCode.Conflict);
            await AssertAllowedAsync(r[6], "submit", HttpStatusCode.OK, HttpStatusCode.Conflict);
            await AssertConsistentAsync($"race19 #{i}");
        }
    }
}

/// <summary>Race 20: a statistics lock that cannot be acquired in time rolls the change back.</summary>
public class Phase6LockTimeoutTests
{
    private sealed class ShortTimeoutFactory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            ["Statistics:LockTimeoutMilliseconds"] = "300",
        };
    }

    [Fact]
    public async Task Race20_a_held_lock_times_out_with_a_clean_refusal_and_nothing_is_written()
    {
        var factory = new ShortTimeoutFactory();
        TestDatabase.EnsureSafe(factory.Database.ConnectionString);
        try
        {
            using (var scope = factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
            var data = new TestData(factory);
            var trainer = await data.CreateUserAsync(Role.Trainer);
            var user = await data.CreateUserAsync(Role.Student);
            var student = await data.ClientForAsync(user);

            for (var i = 0; i < 50; i++)
            {
                var problem = await data.CreateProblemAsync(trainer);
                await using (var holder = new SqlConnection(factory.Database.ConnectionString))
                {
                    await holder.OpenAsync();
                    await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
                    await using (var command = holder.CreateCommand())
                    {
                        command.Transaction = transaction;
                        command.CommandText = $"EXEC sp_getapplock @Resource = 'pmo:{(i % 2 == 0 ? "student" : "problem")}-stats:{(i % 2 == 0 ? user.StudentId : problem)}', @LockMode = 'Exclusive', @LockOwner = 'Transaction'";
                        await command.ExecuteNonQueryAsync();
                    }

                    var refused = await student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "x" });
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
                    Assert.Equal("SERVER_BUSY", await refused.ErrorCodeAsync());
                    Assert.True(refused.Headers.RetryAfter is not null);
                    Assert.DoesNotContain("sp_getapplock", await refused.Content.ReadAsStringAsync());
                    await transaction.RollbackAsync();
                }

                // Nothing was written, and the refused request left no lock behind.
                Assert.Equal(0, await P6.Db(factory, db => db.ProblemBankSubmissions.CountAsync(b => b.ProblemId == problem)));
                Assert.Equal(HttpStatusCode.OK, (await student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "x" })).StatusCode);
                (await P6.OracleAsync(factory)).AssertAllStoredCounters($"timeout #{i}");
            }
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }
}
