using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>Records the text of every command while armed.</summary>
public sealed class SqlCapture : DbCommandInterceptor
{
    private readonly List<string> _texts = [];
    private volatile bool _armed;

    public IReadOnlyList<string> Arm() { lock (_texts) _texts.Clear(); _armed = true; return _texts; }
    public List<string> Disarm() { _armed = false; lock (_texts) return [.. _texts]; }

    private void Add(DbCommand c) { if (_armed) lock (_texts) _texts.Add(c.CommandText); }
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r) { Add(c); return r; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken t = default) { Add(c); return ValueTask.FromResult(r); }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<object> r, CancellationToken t = default) { Add(c); return ValueTask.FromResult(r); }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<int> r, CancellationToken t = default) { Add(c); return ValueTask.FromResult(r); }
}

/// <summary>A disposable database of its own whose commands can be recorded.</summary>
public sealed class SqlCaptureHost : IAsyncLifetime
{
    private sealed class Factory : PmoApiFactory
    {
        public SqlCapture Capture { get; } = new();
        protected override void ConfigureExtraServices(IServiceCollection services) =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(Capture));
    }

    private readonly Factory _factory = new();
    public PmoApiFactory Api => _factory;
    public SqlCapture Capture => _factory.Capture;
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
/// PERF-02 (7-D8): the problem list computes its counts with grouped joins in one statement
/// (no per-row subqueries), and the counts mean exactly what they meant before: every bank
/// submission (published or not) plus every contest submission, and every comment.
/// </summary>
public class Phase7ProblemListTests(SqlCaptureHost host) : IClassFixture<SqlCaptureHost>
{
    private Task<T> Db<T>(Func<AppDbContext, Task<T>> action) => Run(action);

    private async Task<T> Run<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = host.Api.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task AddCommentsAsync(int problemId, TestUser author, int count, int? parentId = null) => Run(async db =>
    {
        for (var i = 0; i < count; i++)
            db.ProblemComments.Add(new ProblemComment
            {
                ProblemId = problemId, UserId = author.UserId, ParentCommentId = parentId,
                Body = "synthetic comment", CreatedAt = host.Api.Clock.UtcNow,
            });
        return await db.SaveChangesAsync();
    });

    [Fact]
    public async Task Counts_match_the_stored_rows_and_the_list_is_one_statement_without_per_row_subqueries()
    {
        var data = host.Data;
        var trainer = await data.CreateUserAsync(Role.Trainer);
        var s1 = await data.CreateUserAsync(Role.Student);
        var s2 = await data.CreateUserAsync(Role.Student);
        var s3 = await data.CreateUserAsync(Role.Student);
        var admin = await data.CreateUserAsync(Role.Admin);

        var quiet = await data.CreateProblemAsync(trainer);                 // no activity at all
        var busy = await data.CreateProblemAsync(trainer);
        var commentedOnly = await data.CreateProblemAsync(trainer);
        var archived = await data.CreateProblemAsync(trainer, deleted: true);

        // busy: 2 bank submissions (one unpublished, still counted) + 1 contest submission; 3 comments incl. a reply.
        await data.AddBankSubmissionAsync(busy, s1, "bank one");
        await data.AddBankSubmissionAsync(busy, s2, "bank two", published: false);
        var contest = await data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1),
            ContestStatus.Running, busy, s3);
        await data.AddContestSubmissionAsync(contest, s3, "contest one");
        await AddCommentsAsync(busy, s1, 2);
        var parent = await Db(db => db.ProblemComments.Where(c => c.ProblemId == busy).Select(c => c.Id).FirstAsync());
        await AddCommentsAsync(busy, s2, 1, parent);
        await AddCommentsAsync(commentedOnly, s3, 4);
        await data.AddBankSubmissionAsync(archived, s1, "archived");
        await AddCommentsAsync(archived, s1, 1);

        var client = await data.ClientForAsync(admin);
        host.Capture.Arm();
        var response = await client.GetAsync("/api/Problems");
        var commands = host.Capture.Disarm();
        response.EnsureSuccessStatusCode();
        var list = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .ToDictionary(p => p.GetProperty("id").GetInt32());

        // Oracle: count the stored rows directly, for every listed problem.
        foreach (var (id, item) in list)
        {
            var submissions = await Db(db => db.ProblemBankSubmissions.CountAsync(s => s.ProblemId == id))
                            + await Db(db => db.ProblemStudents.CountAsync(s => s.ProblemId == id));
            var comments = await Db(db => db.ProblemComments.CountAsync(c => c.ProblemId == id));
            Assert.Equal(submissions, item.GetProperty("submissionCount").GetInt32());
            Assert.Equal(comments, item.GetProperty("commentCount").GetInt32());
        }

        // The known cases, explicitly.
        Assert.Equal((0, 0), (list[quiet].GetProperty("submissionCount").GetInt32(), list[quiet].GetProperty("commentCount").GetInt32()));
        Assert.Equal((3, 3), (list[busy].GetProperty("submissionCount").GetInt32(), list[busy].GetProperty("commentCount").GetInt32()));
        Assert.Equal((0, 4), (list[commentedOnly].GetProperty("submissionCount").GetInt32(), list[commentedOnly].GetProperty("commentCount").GetInt32()));
        Assert.False(list.ContainsKey(archived));
        Assert.True(list[busy].TryGetProperty("statement", out _));   // 7-D8: the statement stays in the list

        // One statement reads the problems with their counts: grouped joins, no correlated COUNT per row.
        var listStatements = commands.Where(t => t.Contains("[Statement]") && t.Contains("[ProblemComments]")).ToList();
        var sql = Assert.Single(listStatements);
        Assert.Equal(3, Regex.Matches(sql, "GROUP BY").Count);
        Assert.DoesNotMatch(new Regex(@"\(\s*SELECT COUNT\(\*\)"), sql);
    }
}
