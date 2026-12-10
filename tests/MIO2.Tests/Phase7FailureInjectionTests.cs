using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Phase 7 (BUG-09 R4): an edit of an upcoming contest that changes its title, description,
/// problems and group at once is one unit. A failure at any point — the contest lock, the group
/// locks, the write, or the commit — leaves the contest exactly as it was, holds no lock, and the
/// same edit succeeds afterwards.
/// </summary>
public class Phase7FailureInjectionTests(FaultHost host) : IClassFixture<FaultHost>
{
    private PmoApiFactory F => host.Api;
    private FaultInterceptor Faults => host.Faults;
    private TestData Data => host.Data;

    public static TheoryData<string> Points => new() { "contest-lock", "group-lock", "write", "commit" };

    private void Arm(string point)
    {
        switch (point)
        {
            case "contest-lock": Faults.FailCommand(sql => sql.Contains("sp_getapplock") && sql.Contains("pmo:contest-lifecycle:")); break;
            case "group-lock": Faults.FailCommand(sql => sql.Contains("sp_getapplock") && sql.Contains("pmo:group:")); break;
            case "write": Faults.FailCommand(sql => sql.Contains("UPDATE [Contests]") || sql.Contains("INSERT INTO [GroupContests]") || sql.Contains("DELETE FROM [GroupContests]")); break;
            case "commit": Faults.FailNextCommit(); break;
        }
    }

    private Task<(string Title, string? Description, List<int> Problems, List<int> Groups)> StateAsync(int contestId) =>
        P6.Db(F, async db =>
        {
            var c = await db.Contests.Include(x => x.Problems).SingleAsync(x => x.Id == contestId);
            var groups = await db.GroupContests.Where(gc => gc.ContestId == contestId).Select(gc => gc.GroupId).ToListAsync();
            return (c.Title, c.Description, c.Problems.Select(p => p.ID).OrderBy(x => x).ToList(), groups);
        });

    [Theory]
    [MemberData(nameof(Points))]
    public async Task Failed_contest_edit_changes_nothing_and_the_retry_applies_everything(string point)
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var contest = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
        var newProblem = await Data.CreateProblemAsync(trainerUser);
        var newGroup = await Data.CreateGroupAsync(trainerUser);
        var before = await StateAsync(contest.ContestId);
        var edit = new { title = "Edited " + point, description = "New description", problemIds = new[] { newProblem }, groupId = newGroup };

        Arm(point);
        var response = await trainer.PutAsJsonAsync($"/Contest/{contest.ContestId}", edit);
        Faults.Disarm();
        Assert.True(Faults.Fired, $"{point}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("injected", await response.Content.ReadAsStringAsync());

        var after = await StateAsync(contest.ContestId);
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.Description, after.Description);
        Assert.Equal(before.Problems, after.Problems);
        Assert.Equal(before.Groups, after.Groups);
        await AssertNoApplicationLocksAsync();

        var retry = await trainer.PutAsJsonAsync($"/Contest/{contest.ContestId}", edit);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var done = await StateAsync(contest.ContestId);
        Assert.Equal("Edited " + point, done.Title);
        Assert.Equal("New description", done.Description);
        Assert.Equal(new[] { newProblem }, done.Problems);
        Assert.Equal(new[] { newGroup }, done.Groups);
        (await P6.OracleAsync(F)).AssertAllStoredCounters(point);
        await AssertNoApplicationLocksAsync();
    }

    private async Task AssertNoApplicationLocksAsync()
    {
        await using var connection = new SqlConnection(F.Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID()";
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
    }
}
