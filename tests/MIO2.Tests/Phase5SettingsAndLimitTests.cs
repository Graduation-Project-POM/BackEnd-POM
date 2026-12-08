using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Phase 5a — system settings (D-02, OD-32) and the bank submission limit (D-01, D-03, OD-21).
/// Tests that change the limit always put the default (5) back, because the test host is shared.
/// </summary>
[Collection(ApiCollection.Name)]
public class SystemSettingsTests(ApiFixture api)
{
    private const string Route = "/api/Settings/problem-bank";

    private async Task SetLimitDirectAsync(int value) =>
        await api.WithDbAsync(db => db.Database.ExecuteSqlAsync(
            $"UPDATE SystemSettings SET [Value] = {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}, UpdatedByUserId = NULL WHERE [Key] = {SystemSettingKeys.BankSubmissionLimit}"));

    private static StringContent Json(string raw) => new(raw, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Default_is_five_and_any_signed_in_user_can_read_it_but_anonymous_cannot()
    {
        foreach (var role in new[] { Role.Student, Role.Trainer, Role.Admin })
        {
            var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(role));
            var body = await (await client.GetAsync(Route)).ReadJsonAsync();
            Assert.Equal(5, body.GetProperty("maxSubmissionsPerStudentPerProblem").GetInt32());
            Assert.Equal(1, body.GetProperty("minimum").GetInt32());
            Assert.Equal(100, body.GetProperty("maximum").GetInt32());

            var all = await (await client.GetAsync("/api/Settings")).ReadJsonAsync();
            Assert.Equal(5, all.GetProperty("problemBank").GetProperty("maxSubmissionsPerStudentPerProblem").GetInt32());
            // Nothing else is exposed through the settings API.
            Assert.Equal(["problemBank"], all.EnumerateObject().Select(p => p.Name).ToArray());
        }

        var anonymous = api.Data.AnonymousClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/Settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsync(Route, Json("{\"maxSubmissionsPerStudentPerProblem\":7}"))).StatusCode);
    }

    [Fact]
    public async Task Only_an_administrator_can_change_the_limit_and_the_change_is_recorded()
    {
        var admin = await api.Data.CreateUserAsync(Role.Admin);
        try
        {
            foreach (var role in new[] { Role.Student, Role.Trainer })
            {
                var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(role));
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync(Route, Json("{\"maxSubmissionsPerStudentPerProblem\":7}"))).StatusCode);
            }
            Assert.Equal("5", await ValueAsync());

            var adminClient = await api.Data.ClientForAsync(admin);
            var response = await adminClient.PutAsync(Route, Json("{\"maxSubmissionsPerStudentPerProblem\":7}"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(7, (await response.ReadJsonAsync()).GetProperty("maxSubmissionsPerStudentPerProblem").GetInt32());

            var row = await api.WithDbAsync(db => db.SystemSettings.AsNoTracking().SingleAsync(s => s.Key == SystemSettingKeys.BankSubmissionLimit));
            Assert.Equal("7", row.Value);
            Assert.Equal(admin.UserId, row.UpdatedByUserId);

            // An administrator who has been deactivated cannot change it any more.
            await api.WithDbAsync(db => db.Users.Where(u => u.Id == admin.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminClient.PutAsync(Route, Json("{\"maxSubmissionsPerStudentPerProblem\":9}"))).StatusCode);
            Assert.Equal("7", await ValueAsync());
        }
        finally
        {
            await SetLimitDirectAsync(5);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":null}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":\"5\"}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":\"abc\"}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":5.5}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":5.0}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":1e1}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":true}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":0}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":-3}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":101}")]
    [InlineData("{\"maxSubmissionsPerStudentPerProblem\":99999999999}")]
    [InlineData("[7]")]
    public async Task Invalid_values_are_refused_and_change_nothing(string body)
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var response = await admin.PutAsync(Route, Json(body));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_SETTING_VALUE", await response.ErrorCodeAsync());
        Assert.Equal("5", await ValueAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task Boundary_values_are_accepted(int value)
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        try
        {
            var response = await admin.PutAsync(Route, Json($"{{\"maxSubmissionsPerStudentPerProblem\":{value}}}"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(value.ToString(), await ValueAsync());
        }
        finally
        {
            await SetLimitDirectAsync(5);
        }
    }

    [Fact]
    public async Task Simultaneous_changes_leave_exactly_one_valid_row()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        try
        {
            var values = Enumerable.Range(3, 10).ToArray();
            var responses = await Task.WhenAll(values.Select(v => admin.PutAsync(Route, Json($"{{\"maxSubmissionsPerStudentPerProblem\":{v}}}"))));
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.Equal(1, await api.WithDbAsync(db => db.SystemSettings.CountAsync()));
            Assert.Contains(int.Parse(await ValueAsync()), values);
        }
        finally
        {
            await SetLimitDirectAsync(5);
        }
    }

    [Fact]
    public async Task Invalid_stored_value_refuses_submissions_instead_of_guessing()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        var client = await api.Data.ClientForAsync(student);
        try
        {
            await api.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
                $"UPDATE SystemSettings SET [Value] = N'zero' WHERE [Key] = N'{SystemSettingKeys.BankSubmissionLimit}'"));
            var response = await client.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "x" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("SETTING_INVALID", await response.ErrorCodeAsync());
            Assert.Equal(0, await api.WithDbAsync(db => db.ProblemBankSubmissions.CountAsync(s => s.ProblemId == problemId)));
        }
        finally
        {
            await SetLimitDirectAsync(5);
        }
    }

    private Task<string> ValueAsync() => api.WithDbAsync(db => db.SystemSettings.AsNoTracking()
        .Where(s => s.Key == SystemSettingKeys.BankSubmissionLimit).Select(s => s.Value).SingleAsync());
}

[Collection(ApiCollection.Name)]
public class BankSubmissionLimitTests(ApiFixture api)
{
    private static string Submit(int problemId) => $"/api/Problems/{problemId}/bank-submit";

    private Task<int> CountAsync(int problemId, TestUser student) => api.WithDbAsync(db =>
        db.ProblemBankSubmissions.CountAsync(s => s.ProblemId == problemId && s.StudentId == student.StudentId));

    private async Task SetLimitAsync(int value) =>
        await api.WithDbAsync(db => db.Database.ExecuteSqlAsync(
            $"UPDATE SystemSettings SET [Value] = {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}, UpdatedByUserId = NULL WHERE [Key] = {SystemSettingKeys.BankSubmissionLimit}"));

    [Fact]
    public async Task Five_submissions_succeed_the_sixth_is_refused_and_nothing_is_stored()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var other = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        var otherProblemId = await api.Data.CreateProblemAsync(null);
        var client = await api.Data.ClientForAsync(student);

        for (var i = 1; i <= 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = $"try {i}" })).StatusCode);

        var refused = await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "try 6" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await refused.ReadJsonAsync();
        Assert.Equal("BANK_SUBMISSION_LIMIT_REACHED", body.GetProperty("code").GetString());
        Assert.Equal(5, body.GetProperty("details").GetProperty("limit").GetInt32());
        Assert.Equal(5, body.GetProperty("details").GetProperty("used").GetInt32());
        Assert.Equal(5, await CountAsync(problemId, student));

        // Another problem and another student are unaffected.
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Submit(otherProblemId), new { solutionText = "other problem" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await (await api.Data.ClientForAsync(other)).PostAsJsonAsync(Submit(problemId), new { solutionText = "other student" })).StatusCode);

        var limit = await (await client.GetAsync($"/api/Problems/{problemId}/bank/submission-limit")).ReadJsonAsync();
        Assert.Equal(5, limit.GetProperty("limit").GetInt32());
        Assert.Equal(5, limit.GetProperty("used").GetInt32());
        Assert.Equal(0, limit.GetProperty("remaining").GetInt32());
    }

    [Fact]
    public async Task Drafts_count_and_publishing_or_hiding_does_not_change_the_count()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        var ids = new List<int>();
        for (var i = 0; i < 3; i++) ids.Add(await api.Data.AddBankSubmissionAsync(problemId, student, $"published {i}"));
        for (var i = 0; i < 2; i++) ids.Add(await api.Data.AddBankSubmissionAsync(problemId, student, $"draft {i}", published: false));
        var client = await api.Data.ClientForAsync(student);

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "sixth" })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PatchAsJsonAsync($"/api/Problems/bank-submissions/{ids[0]}/visibility", new { isPublished = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PatchAsJsonAsync($"/api/Problems/bank-submissions/{ids[4]}/visibility", new { isPublished = true })).StatusCode);
        Assert.Equal(5, (await (await client.GetAsync($"/api/Problems/{problemId}/bank/submission-limit")).ReadJsonAsync()).GetProperty("used").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "still sixth" })).StatusCode);
        Assert.Equal(5, await CountAsync(problemId, student));

        // Drafts never count as solved; several published submissions count once (D-04).
        var solved = await api.WithDbAsync(db => db.Students.Where(s => s.Id == student.StudentId).Select(s => s.ProblemSolved).SingleAsync());
        Assert.Equal(1, solved);
    }

    [Fact]
    public async Task Deleting_a_submission_frees_exactly_one_slot()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        var ids = new List<int>();
        for (var i = 0; i < 5; i++) ids.Add(await api.Data.AddBankSubmissionAsync(problemId, student, $"s{i}"));
        var client = await api.Data.ClientForAsync(student);

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "blocked" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/Problems/bank-submissions/{ids[0]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "after delete" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "blocked again" })).StatusCode);
        Assert.Equal(5, await CountAsync(problemId, student));
    }

    [Fact]
    public async Task A_refused_or_invalid_submission_does_not_use_a_slot()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        for (var i = 0; i < 4; i++) await api.Data.AddBankSubmissionAsync(problemId, student, $"s{i}");
        var client = await api.Data.ClientForAsync(student);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "" })).StatusCode);
        Assert.Equal(4, await CountAsync(problemId, student));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "fifth" })).StatusCode);
    }

    [Fact]
    public async Task Lowering_keeps_every_submission_and_raising_allows_more()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        for (var i = 0; i < 4; i++) await api.Data.AddBankSubmissionAsync(problemId, student, $"s{i}", published: i % 2 == 0);
        var before = await api.WithDbAsync(db => db.ProblemBankSubmissions.AsNoTracking()
            .Where(s => s.ProblemId == problemId).OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.SolutionText, s.IsPublished, s.SubmittedAt }).ToListAsync());
        var client = await api.Data.ClientForAsync(student);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/Settings/problem-bank", new { maxSubmissionsPerStudentPerProblem = 2 })).StatusCode);
            var after = await api.WithDbAsync(db => db.ProblemBankSubmissions.AsNoTracking()
                .Where(s => s.ProblemId == problemId).OrderBy(s => s.Id)
                .Select(s => new { s.Id, s.SolutionText, s.IsPublished, s.SubmittedAt }).ToListAsync());
            Assert.Equal(before, after);                    // nothing deleted, hidden or changed
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "over" })).StatusCode);

            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/Settings/problem-bank", new { maxSubmissionsPerStudentPerProblem = 6 })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "fifth" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "sixth" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "seventh" })).StatusCode);
            Assert.Equal(6, await CountAsync(problemId, student));
        }
        finally
        {
            await SetLimitAsync(5);
        }
    }

    [Fact]
    public async Task Contest_submissions_are_not_counted_and_the_running_contest_restriction_comes_first()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(trainer);

        // Contest work on the same problem in an ended contest does not use bank slots.
        var ended = await api.Data.CreateContestAsync(trainer, TimeSpan.FromDays(-3), TimeSpan.FromDays(-2), problemId: problemId, students: student);
        await api.Data.AddContestSubmissionAsync(ended, student, "contest answer");
        for (var i = 0; i < 4; i++) await api.Data.AddBankSubmissionAsync(problemId, student, $"s{i}");
        var client = await api.Data.ClientForAsync(student);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "fifth" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "sixth" })).StatusCode);

        // The problem is now in a running contest of the student: the restriction answers first,
        // and contest submission stays available although the bank limit is reached.
        var running = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), problemId: problemId, students: student);
        var bank = await client.PostAsJsonAsync(Submit(problemId), new { solutionText = "during contest" });
        Assert.Equal(HttpStatusCode.Forbidden, bank.StatusCode);
        Assert.Equal("RESTRICTED_DURING_CONTEST", await bank.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/Problems/{problemId}/bank/submission-limit")).StatusCode);
        var contest = await client.PostAsJsonAsync($"/api/Problems/{problemId}/submit", new { solutionText = "contest during limit", contestId = running.ContestId });
        Assert.Equal(HttpStatusCode.OK, contest.StatusCode);
        Assert.Equal(5, await CountAsync(problemId, student));
    }

    [Fact]
    public async Task Ten_simultaneous_submissions_with_four_stored_let_exactly_one_through()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        for (var i = 0; i < 4; i++) await api.Data.AddBankSubmissionAsync(problemId, student, $"s{i}");
        var client = await api.Data.ClientForAsync(student);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => client.PostAsJsonAsync(Submit(problemId), new { solutionText = $"parallel {i}" })));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(5, await CountAsync(problemId, student));
    }

    [Fact]
    public async Task Simultaneous_deletions_and_submissions_never_exceed_the_limit()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        var ids = new List<int>();
        for (var i = 0; i < 5; i++) ids.Add(await api.Data.AddBankSubmissionAsync(problemId, student, $"s{i}"));
        var client = await api.Data.ClientForAsync(student);

        var deletes = ids.Take(2).Select(id => client.DeleteAsync($"/api/Problems/bank-submissions/{id}"));
        var creates = Enumerable.Range(0, 6).Select(i => client.PostAsJsonAsync(Submit(problemId), new { solutionText = $"race {i}" }));
        var all = await Task.WhenAll(deletes.Concat(creates));

        Assert.All(all.Take(2), r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));
        var created = all.Skip(2).Count(r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(all.Skip(2), r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
        var final = await CountAsync(problemId, student);
        Assert.True(final <= 5, $"count {final} exceeds the limit");
        Assert.Equal(3 + created, final);
    }

    [Fact]
    public async Task Simultaneous_limit_changes_and_submissions_never_exceed_the_largest_limit_in_force()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        var client = await api.Data.ClientForAsync(student);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        try
        {
            var changes = new[] { 2, 3, 4 }.Select(v => admin.PutAsJsonAsync("/api/Settings/problem-bank", new { maxSubmissionsPerStudentPerProblem = v }));
            var creates = Enumerable.Range(0, 8).Select(i => client.PostAsJsonAsync(Submit(problemId), new { solutionText = $"race {i}" }));
            var all = await Task.WhenAll(changes.Concat(creates));
            Assert.All(all.Take(3), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.True(await CountAsync(problemId, student) <= 4);
        }
        finally
        {
            await SetLimitAsync(5);
        }
    }
}

/// <summary>M-07 on fresh and populated disposable databases.</summary>
[Collection(ApiCollection.Name)]
public class SystemSettingsMigrationTests(ApiFixture api)
{
    private const string Previous = "20261205185201_AllowEmailChangeTokenPurpose";
    private const string Settings = "20261206112638_AddSystemSettings";

    private static string Scalar(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "<null>";
    }

    private static void Execute(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task Fresh_database_has_the_seeded_default_and_the_counting_index()
    {
        var (seed, count, applied) = await api.WithDbAsync(async db => (
            await db.SystemSettings.AsNoTracking().SingleAsync(),
            await db.SystemSettings.CountAsync(),
            (await db.Database.GetAppliedMigrationsAsync()).ToList()));
        Assert.Contains(Settings, applied);
        Assert.Equal(applied.IndexOf(Previous) + 1, applied.IndexOf(Settings));
        Assert.Equal(1, count);
        Assert.Equal(SystemSettingKeys.BankSubmissionLimit, seed.Key);
        Assert.Null(seed.UpdatedByUserId);
        Assert.False(await api.WithDbAsync(db => Task.FromResult(db.Database.HasPendingModelChanges())));
    }

    [Fact]
    public async Task Upgrade_keeps_every_row_adds_only_the_new_table_and_index_and_rollback_refuses_to_lose_changes()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Previous);

            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID, EmailVerificationExempt, MustChangePassword)
                VALUES ('Synthetic', 'Student', 'student@example.test', 'syn.student', 0x01, 0x02, 'legacy/profile.png', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 3, 1, 0);
                INSERT INTO Students (UserId, GradeLevel, City, SchoolName, NationalId, IsAccepted, ProblemSolved, Score, TotalPoints, JoinYear) SELECT Id, '10', 'Testville', 'Synthetic School', '900000001', 1, 0, 0, 0, '2026-01-01' FROM Users WHERE UserName = 'syn.student';
                """);
            Execute(database, """
                INSERT INTO Problems (Title, Statement, Topic, Difficulty, IsPublished, IsBankProblem, IsBankVisible, Points, CreatedAt, UpdatedAt, IsDeleted, SolvedCount, VersionNumber, PhotoFileKey)
                VALUES ('P', 'S', 'T', 1, 1, 1, 1, 10, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 0, 1, 'https://external.example/old.png');
                """);
            Execute(database, """
                INSERT INTO ProblemBankSubmissions (ProblemId, StudentId, SolutionText, SolutionPhotoKey, SubmittedAt, IsPublished)
                SELECT p.ID, s.Id, CONCAT('row ', n.n), '/uploads/legacy.png', SYSUTCDATETIME(), CASE WHEN n.n % 2 = 0 THEN 1 ELSE 0 END
                FROM Problems p CROSS JOIN Students s CROSS JOIN (VALUES (1),(2),(3),(4),(5),(6),(7)) n(n);
                """);

            const string rows = "SELECT STRING_AGG(CONCAT(Id, ':', ProblemId, ':', StudentId, ':', SolutionText, ':', SolutionPhotoKey, ':', IsPublished), '|') WITHIN GROUP (ORDER BY Id) FROM ProblemBankSubmissions";
            const string images = "SELECT CONCAT((SELECT ProfileImageUrl FROM Users), '|', (SELECT PhotoFileKey FROM Problems))";
            var before = Scalar(database, rows);
            var imagesBefore = Scalar(database, images);
            var tableBefore = Scalar(database, "SELECT OBJECT_ID('ProblemBankSubmissions')");

            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Settings);

            Assert.Equal(before, Scalar(database, rows));                       // 7 rows over the new default: all kept
            Assert.Equal(imagesBefore, Scalar(database, images));
            Assert.Equal(tableBefore, Scalar(database, "SELECT OBJECT_ID('ProblemBankSubmissions')"));
            Assert.Equal("5", Scalar(database, "SELECT [Value] FROM SystemSettings"));
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.indexes WHERE name = 'IX_ProblemBankSubmissions_StudentId'"));
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.indexes WHERE name = 'IX_ProblemBankSubmissions_StudentId_ProblemId'"));
            // The primary key prevents a second row for the same setting.
            Assert.Throws<SqlException>(() => Execute(database,
                "INSERT INTO SystemSettings ([Key], [Value], UpdatedAt) VALUES (N'ProblemBank.MaxSubmissionsPerStudentPerProblem', N'9', SYSUTCDATETIME())"));

            // Untouched seed: rollback and re-apply are clean.
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Previous);
            Assert.Equal("", Scalar(database, "SELECT OBJECT_ID('SystemSettings')"));   // table gone (NULL)
            Assert.Equal(before, Scalar(database, rows));
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Settings);
            Assert.Equal("5", Scalar(database, "SELECT [Value] FROM SystemSettings"));

            // After an administrator change, rollback is refused and nothing is lost.
            Execute(database, "UPDATE SystemSettings SET [Value] = N'8', UpdatedByUserId = (SELECT Id FROM Users)");
            await using (var db = new AppDbContext(options))
                await Assert.ThrowsAnyAsync<Exception>(() => db.GetService<IMigrator>().MigrateAsync(Previous));
            Assert.Equal("8", Scalar(database, "SELECT [Value] FROM SystemSettings"));
            Assert.Equal(before, Scalar(database, rows));
            Assert.Equal("1", Scalar(database, $"SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '{Settings}'"));
        }
        finally
        {
            database.Drop();
        }
    }
}
