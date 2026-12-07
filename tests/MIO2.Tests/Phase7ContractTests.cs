using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.DTOs.ProblemDTOs;
using MIO.Core.Enums;
using MIO2.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Phase 7A: BUG-10 (length caps, 7-D4), BUG-12 (roster names, 7-D13), BUG-14 (retired
/// creation endpoints, 7-D2), BUG-18 (contest title/description semantics, 7-D5) and BUG-20
/// (dates from the application clock).
/// </summary>
[Collection(ApiCollection.Name)]
public class Phase7ContractTests(ApiFixture api)
{
    private PmoApiFactory F => api.Factory;
    private TestData Data => api.Data;

    // ── BUG-10: length caps ──────────────────────────────────────────────────────────

    /// <summary>A text of exactly <paramref name="length"/> UTF-16 units (what nvarchar(n) counts).</summary>
    private static string Text(int length, string kind) => kind switch
    {
        "latin" => new string('x', length),
        "arabic" => new string('ع', length),
        // Surrogate pairs: each emoji counts as two units, for the cap as for the column.
        "emoji" => string.Concat(Enumerable.Repeat("😀", length / 2)) + (length % 2 == 1 ? "x" : ""),
        // Mathematical alphanumerics (outside the BMP) mixed with BMP math operators.
        "math" => string.Concat(Enumerable.Repeat("𝑥∑", length / 3)) + new string('+', length % 3),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private sealed record Target(Func<string?, Task<HttpResponseMessage>> Send, Func<Task<string?>> Read);

    private async Task<Target> TargetAsync(string field)
    {
        switch (field)
        {
            case "contest.title":
            case "contest.description":
            {
                var trainerUser = await Data.CreateUserAsync(Role.Trainer);
                var trainer = await Data.ClientForAsync(trainerUser);
                var contest = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
                var isTitle = field == "contest.title";
                return new Target(
                    v => trainer.PutAsJsonAsync($"/Contest/{contest.ContestId}", isTitle ? new { title = v, description = (string?)null } : new { title = (string?)null, description = v }),
                    () => api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).Select(c => isTitle ? c.Title : c.Description).SingleAsync()));
            }
            case "group.name":
            case "group.description":
            {
                var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
                var group = await Data.CreateGroupAsync(await Data.CreateUserAsync(Role.Trainer));
                var isName = field == "group.name";
                return new Target(
                    v => admin.PutAsJsonAsync($"/Group/{group}", isName ? new { name = v, description = (string?)"kept" } : new { name = (string?)"Group name", description = v }),
                    () => api.WithDbAsync(db => db.Groups.Where(g => g.Id == group).Select(g => isName ? g.Name : g.Description).SingleAsync()));
            }
            case "problem.statement":
            case "problem.constraints":
            {
                var trainerUser = await Data.CreateUserAsync(Role.Trainer);
                var trainer = await Data.ClientForAsync(trainerUser);
                var problem = await Data.CreateProblemAsync(trainerUser);
                var isStatement = field == "problem.statement";
                return new Target(
                    v => trainer.PutAsJsonAsync($"/api/Problems/{problem}", new
                    {
                        title = "Bounded", topic = "Testing", difficulty = (int)Difficulty.Medium, points = 100, isPublished = true,
                        statement = isStatement ? v : "statement", constraints = isStatement ? "c" : v,
                    }),
                    () => api.WithDbAsync(db => db.Problems.Where(p => p.ID == problem).Select(p => isStatement ? p.Statement : p.Constraints).SingleAsync()));
            }
            case "bank.solution":
            {
                var problem = await Data.CreateProblemAsync(await Data.CreateUserAsync(Role.Trainer));
                var user = await Data.CreateUserAsync(Role.Student);
                var student = await Data.ClientForAsync(user);
                return new Target(
                    v => student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = v }),
                    () => api.WithDbAsync(db => db.ProblemBankSubmissions.Where(b => b.ProblemId == problem && b.StudentId == user.StudentId)
                        .OrderByDescending(b => b.Id).Select(b => b.SolutionText).FirstOrDefaultAsync()));
            }
            case "contest.solution":
            {
                var user = await Data.CreateUserAsync(Role.Student);
                var student = await Data.ClientForAsync(user);
                var contest = await P6.RunningContestAsync(Data, await Data.CreateUserAsync(Role.Trainer), user);
                return new Target(
                    v => student.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", new { solutionText = v, contestId = contest.ContestId }),
                    () => api.WithDbAsync(db => db.ProblemStudents.Where(s => s.ContestId == contest.ContestId && s.StudentId == user.StudentId)
                        .Select(s => s.SubmittedSolutionText).FirstOrDefaultAsync()));
            }
            case "grade.feedback":
            {
                var trainerUser = await Data.CreateUserAsync(Role.Trainer);
                var trainer = await Data.ClientForAsync(trainerUser);
                var user = await Data.CreateUserAsync(Role.Student);
                var contest = await P6.RunningContestAsync(Data, trainerUser, user);
                var submission = await Data.AddContestSubmissionAsync(contest, user, "answer");
                await P6.EndAsync(F, contest.ContestId);             // grading starts after the end
                return new Target(
                    v => trainer.PutAsJsonAsync($"/api/Problems/submissions/{submission}/grade", new { grade = 50, feedback = v }),
                    () => api.WithDbAsync(db => db.ProblemStudents.Where(s => s.Id == submission).Select(s => s.Feedback).SingleAsync()));
            }
            case "user.firstName":
            {
                var user = await Data.CreateUserAsync(Role.Student);
                var client = await Data.ClientForAsync(user);
                return new Target(
                    v => client.PutAsJsonAsync("/User/me", new { firstName = v, lastName = "Synthetic", email = user.Email, userName = user.UserName, profileImageUrl = "" }),
                    () => api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => (string?)u.FirstName).SingleAsync()));
            }
            case "student.city":
            {
                var user = await Data.CreateUserAsync(Role.Student);
                var client = await Data.ClientForAsync(user);
                return new Target(
                    v => client.PutAsJsonAsync("/Student/me", new { gradeLevel = "10", city = v, schoolName = "Synthetic School", nationalId = "900000001" }),
                    () => api.WithDbAsync(db => db.Students.Where(s => s.Id == user.StudentId).Select(s => (string?)s.City).SingleAsync()));
            }
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    public static TheoryData<string, int> CappedFields => new()
    {
        { "contest.title", 200 }, { "contest.description", 2000 },
        { "group.name", 150 }, { "group.description", 2000 },
        { "problem.statement", 20_000 }, { "problem.constraints", 5_000 },
        { "bank.solution", 20_000 }, { "contest.solution", 20_000 },
        { "grade.feedback", 4_000 }, { "user.firstName", 100 }, { "student.city", 100 },
    };

    [Theory]
    [MemberData(nameof(CappedFields))]
    public async Task Text_up_to_the_cap_is_stored_unchanged_and_one_more_unit_is_refused_before_any_write(string field, int max)
    {
        foreach (var (length, kind) in new[] { (max - 1, "latin"), (max, "latin"), (max, "arabic"), (max, "emoji"), (max, "math") })
        {
            var target = await TargetAsync(field);
            var value = Text(length, kind);
            var response = await target.Send(value);
            Assert.True(response.IsSuccessStatusCode, $"{field} {kind} {length}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            Assert.Equal(value, await target.Read());          // no truncation, no change of the text
        }

        foreach (var kind in new[] { "latin", "arabic", "emoji", "math" })
        {
            var target = await TargetAsync(field);
            var before = await target.Read();
            var response = await target.Send(Text(max + 1, kind));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(before, await target.Read());          // nothing written
        }
    }

    [Theory]
    [MemberData(nameof(CappedFields))]
    public async Task Null_empty_and_whitespace_never_cause_a_server_error_and_a_refusal_writes_nothing(string field, int max)
    {
        _ = max;
        foreach (var value in new[] { null, "", "   " })
        {
            var target = await TargetAsync(field);
            var before = await target.Read();
            var response = await target.Send(value);
            Assert.True(response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.BadRequest,
                $"{field} '{value}': {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            if (!response.IsSuccessStatusCode) Assert.Equal(before, await target.Read());
        }
    }

    [Fact]
    public async Task Serialized_examples_are_capped_at_20000_characters()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        // The overhead of one example around its input, with the serializer the service uses.
        var overhead = JsonSerializer.Serialize(new List<ProblemExampleDto> { new() { Input = "", Output = "" } }).Length;
        Assert.Equal(20_000, ProblemService.MaxSerializedExamplesLength);

        async Task<(HttpResponseMessage Response, string? Stored, int Problem)> SendAsync(int inputLength)
        {
            var problem = await Data.CreateProblemAsync(trainerUser);
            var response = await trainer.PutAsJsonAsync($"/api/Problems/{problem}", new
            {
                title = "Examples", topic = "Testing", difficulty = (int)Difficulty.Medium, points = 100, isPublished = true, statement = "s",
                examples = new[] { new { input = new string('x', inputLength), output = "" } },
            });
            return (response, await api.WithDbAsync(db => db.Problems.Where(p => p.ID == problem).Select(p => p.Examples).SingleAsync()), problem);
        }

        var atMax = await SendAsync(20_000 - overhead);
        Assert.Equal(HttpStatusCode.OK, atMax.Response.StatusCode);
        Assert.Equal(20_000, atMax.Stored!.Length);

        var over = await SendAsync(20_000 - overhead + 1);
        Assert.Equal(HttpStatusCode.BadRequest, over.Response.StatusCode);
        Assert.Equal("EXAMPLES_TOO_LONG", await over.Response.ErrorCodeAsync());
        Assert.Null(over.Stored);

        // Creation is checked the same way, before anything is written.
        var count = await api.WithDbAsync(db => db.Problems.CountAsync());
        var created = await trainer.PostAsJsonAsync("/api/Problems", new
        {
            title = "Examples", topic = "Testing", difficulty = (int)Difficulty.Medium, points = 100, isPublished = true, statement = "s",
            examples = new[] { new { input = new string('x', 20_000), output = "" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.Equal(count, await api.WithDbAsync(db => db.Problems.CountAsync()));
    }

    [Fact]
    public async Task Admin_creation_and_public_registration_refuse_overlong_fields_without_creating_anything()
    {
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        object Body(string firstName, string tag, string? password) => new
        {
            firstName, lastName = "Synthetic", email = $"{tag}@example.test", userName = tag, password, roleID = (int)Role.Student, profileImageUrl = "",
        };

        var ok = "p7len" + Guid.NewGuid().ToString("N")[..10];
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/User", Body(Text(100, "arabic"), ok, null))).StatusCode);
        Assert.Equal(Text(100, "arabic"), await api.WithDbAsync(db => db.Users.Where(u => u.UserName == ok).Select(u => (string?)u.FirstName).SingleAsync()));

        var tooLong = "p7len" + Guid.NewGuid().ToString("N")[..10];
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/User", Body(Text(101, "latin"), tooLong, null))).StatusCode);
        Assert.Equal(0, await api.WithDbAsync(db => db.Users.CountAsync(u => u.UserName == tooLong)));

        // Public registration: an overlong field is a validation error (400), never the silent
        // "accepted" answer, and it is decided from the request alone, so it reveals nothing
        // about existing accounts.
        var anonymous = Data.AnonymousClient();
        var reg = "p7reg" + Guid.NewGuid().ToString("N")[..10];
        var refused = await anonymous.PostAsJsonAsync("/User/register", Body(Text(101, "latin"), reg, TestSecrets.UserPassword));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(0, await api.WithDbAsync(db => db.Users.CountAsync(u => u.UserName == reg)));

        var regOk = "p7reg" + Guid.NewGuid().ToString("N")[..10];
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/User/register", Body(Text(100, "latin"), regOk, TestSecrets.UserPassword))).StatusCode);
        Assert.Equal(1, await api.WithDbAsync(db => db.Users.CountAsync(u => u.UserName == regOk)));
        Assert.Equal(1, await api.WithDbAsync(db => db.Students.CountAsync(s => s.User.UserName == regOk)));
    }

    [Fact]
    public async Task Creation_paths_apply_the_same_caps_before_any_write()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));

        object Problem(string statement, string? constraints) => new
        {
            title = "Create cap", topic = "Testing", difficulty = (int)Difficulty.Medium, points = 100, isPublished = true, statement, constraints,
        };
        var problems = await api.WithDbAsync(db => db.Problems.CountAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await trainer.PostAsJsonAsync("/api/Problems", Problem(Text(20_001, "arabic"), null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await trainer.PostAsJsonAsync("/api/Problems", Problem("s", Text(5_001, "math")))).StatusCode);
        Assert.Equal(problems, await api.WithDbAsync(db => db.Problems.CountAsync()));
        var created = await trainer.PostAsJsonAsync("/api/Problems", Problem(Text(20_000, "arabic"), Text(5_000, "math")));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.ReadJsonAsync()).GetProperty("problemId").GetInt32();
        Assert.Equal(Text(20_000, "arabic"), await api.WithDbAsync(db => db.Problems.Where(p => p.ID == id).Select(p => p.Statement).SingleAsync()));

        var groups = await api.WithDbAsync(db => db.Groups.CountAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/Group", new { name = Text(151, "latin"), trainerId = trainerUser.TrainerId })).StatusCode);
        Assert.Equal(groups, await api.WithDbAsync(db => db.Groups.CountAsync()));

        var group = await Data.CreateGroupAsync(trainerUser);
        var problem = await Data.CreateProblemAsync(trainerUser);
        var now = F.Clock.UtcNow;
        var contests = await api.WithDbAsync(db => db.Contests.CountAsync());
        var tooLong = await trainer.PostAsJsonAsync("/Contest", new
        {
            title = Text(201, "emoji"), startAt = now.AddDays(1), endAt = now.AddDays(2), groupId = group, problemIds = new[] { problem },
        });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(contests, await api.WithDbAsync(db => db.Contests.CountAsync()));
    }

    [Fact]
    public async Task Ended_and_cancelled_contests_keep_their_existing_refusal_for_any_title()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var ended = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(-2), TimeSpan.FromDays(-1), ContestStatus.Running);
        var cancelled = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
        Assert.Equal(HttpStatusCode.OK, (await trainer.PostAsync($"/Contest/{cancelled.ContestId}/cancel", null)).StatusCode);

        foreach (var contest in new[] { ended, cancelled })
        {
            var title = await api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).Select(c => c.Title).SingleAsync());
            foreach (var value in new[] { null, "", "   ", "Valid" })
            {
                var response = await trainer.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { title = value, description = "x" });
                Assert.False(response.IsSuccessStatusCode, $"{contest.ContestId} '{value}'");
                Assert.True((int)response.StatusCode < 500);
                Assert.NotEqual("TITLE_REQUIRED", await response.ErrorCodeAsync());   // the state decides first
                Assert.Equal(title, await api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).Select(c => c.Title).SingleAsync()));
            }
        }
    }

    // ── BUG-12: roster names (7-D13) ───────────────────────────────────────────────────

    [Fact]
    public async Task Roster_shows_real_names_to_the_admin_and_the_groups_trainer_and_usernames_to_students()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var a = await Data.CreateUserAsync(Role.Student);
        var b = await Data.CreateUserAsync(Role.Student);
        var group = await Data.CreateGroupAsync(trainer, a, b);
        var realName = new Dictionary<int, string> { [a.StudentId!.Value] = $"Test {a.UserName}", [b.StudentId!.Value] = $"Test {b.UserName}" };
        var userName = new Dictionary<int, string> { [a.StudentId!.Value] = a.UserName, [b.StudentId!.Value] = b.UserName };

        async Task<Dictionary<int, string>> RosterAsync(HttpClient client)
        {
            var response = await client.GetAsync($"/Group/{group}/students");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore, "the roster must not be cached");
            var json = await response.ReadJsonAsync();
            return json.EnumerateArray().ToDictionary(e => e.GetProperty("studentId").GetInt32(), e => e.GetProperty("fullName").GetString()!);
        }

        Assert.Equal(realName, await RosterAsync(await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin))));
        Assert.Equal(realName, await RosterAsync(await Data.ClientForAsync(trainer)));
        // A student of the group, asking right after the trainer: usernames only, nothing cached.
        Assert.Equal(userName, await RosterAsync(await Data.ClientForAsync(a)));
        Assert.Equal(realName, await RosterAsync(await Data.ClientForAsync(trainer)));

        Assert.Equal(HttpStatusCode.Forbidden, (await (await Data.ClientForAsync(await Data.CreateUserAsync(Role.Trainer))).GetAsync($"/Group/{group}/students")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await Data.ClientForAsync(await Data.CreateUserAsync(Role.Student))).GetAsync($"/Group/{group}/students")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Data.AnonymousClient().GetAsync($"/Group/{group}/students")).StatusCode);
    }

    // ── BUG-14: retired creation endpoints (7-D2) ─────────────────────────────────────

    [Fact]
    public async Task Post_Student_and_post_Trainer_no_longer_exist_and_accounts_are_still_created_through_User()
    {
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var before = await api.WithDbAsync(db => db.Users.CountAsync());
        foreach (var route in new[] { "/Student", "/Trainer" })
        {
            var response = await admin.PostAsJsonAsync(route, new { userId = 1, gradeLevel = "10", city = "x", schoolName = "x", nationalId = "900000001", specialization = "x" });
            Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        }
        Assert.Equal(before, await api.WithDbAsync(db => db.Users.CountAsync()));

        foreach (var role in new[] { Role.Student, Role.Trainer })
        {
            var tag = "p7acct" + Guid.NewGuid().ToString("N")[..10];
            var created = await admin.PostAsJsonAsync("/User", new
            {
                firstName = "Synthetic", lastName = "Account", email = $"{tag}@example.test", userName = tag, roleID = (int)role, profileImageUrl = "",
            });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var profile = await api.WithDbAsync(db => role == Role.Student
                ? db.Students.CountAsync(s => s.User.UserName == tag)
                : db.Trainers.CountAsync(t => t.User.UserName == tag));
            Assert.Equal(1, profile);
        }
    }

    // ── BUG-18: contest title and description (7-D5) ───────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contest_title_and_description_follow_the_approved_semantics(bool running)
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var contest = running
            ? await Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromDays(1), ContestStatus.Running)
            : await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
        var route = $"/Contest/{contest.ContestId}";
        Task<(string Title, string? Description)> StateAsync() => api.WithDbAsync(db =>
            db.Contests.Where(c => c.Id == contest.ContestId).Select(c => new ValueTuple<string, string?>(c.Title, c.Description)).SingleAsync());

        Assert.Equal(HttpStatusCode.OK, (await trainer.PutAsJsonAsync(route, new { title = "Named", description = "Described" })).StatusCode);
        Assert.Equal(("Named", "Described"), await StateAsync());

        // Omitted or null: both kept.
        Assert.Equal(HttpStatusCode.OK, (await trainer.PutAsJsonAsync(route, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await trainer.PutAsJsonAsync(route, new { title = (string?)null, description = (string?)null })).StatusCode);
        Assert.Equal(("Named", "Described"), await StateAsync());

        // An explicit empty description clears it.
        Assert.Equal(HttpStatusCode.OK, (await trainer.PutAsJsonAsync(route, new { description = "" })).StatusCode);
        Assert.Equal(("Named", (string?)null), await StateAsync());

        // An empty or whitespace-only title is refused, and nothing else of that edit is applied.
        foreach (var blank in new[] { "", "   " })
        {
            var refused = await trainer.PutAsJsonAsync(route, new { title = blank, description = "Not applied" });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("TITLE_REQUIRED", await refused.ErrorCodeAsync());
            Assert.Equal(("Named", (string?)null), await StateAsync());
        }
    }

    // ── BUG-20: dates come from the application clock ─────────────────────────────────

    [Fact]
    public async Task Created_dates_come_from_the_application_clock_in_UTC()
    {
        using var travel = F.Clock.Travel(TimeSpan.FromDays(400));
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        var student = await Data.CreateUserAsync(Role.Student);

        var from = F.Clock.UtcNow;
        var group = await admin.PostAsJsonAsync("/Group", new { name = "Clock group " + Guid.NewGuid().ToString("N")[..8], trainerId = trainerUser.TrainerId });
        Assert.Equal(HttpStatusCode.Created, group.StatusCode);
        var groupId = (await group.ReadJsonAsync()).GetProperty("groupId").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = new[] { student.StudentId } })).StatusCode);
        var problem = await trainer.PostAsJsonAsync("/api/Problems", new
        {
            title = "Clock", topic = "Testing", difficulty = (int)Difficulty.Medium, points = 100, isPublished = true, statement = "s",
        });
        Assert.Equal(HttpStatusCode.Created, problem.StatusCode);
        var problemId = (await problem.ReadJsonAsync()).GetProperty("problemId").GetInt32();
        var account = "p7clock" + Guid.NewGuid().ToString("N")[..10];
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/User", new
        {
            firstName = "Clock", lastName = "Student", email = $"{account}@example.test", userName = account, roleID = (int)Role.Student, profileImageUrl = "",
        })).StatusCode);
        var to = F.Clock.UtcNow;

        var days = new[] { DateOnly.FromDateTime(from), DateOnly.FromDateTime(to) };
        Assert.Contains(await api.WithDbAsync(db => db.Groups.Where(g => g.Id == groupId).Select(g => g.StartDate).SingleAsync()), days);
        Assert.Contains(await api.WithDbAsync(db => db.GroupStudents.Where(g => g.GroupId == groupId).Select(g => g.JoinDate).SingleAsync()), days);
        Assert.Contains(await api.WithDbAsync(db => db.Students.Where(s => s.User.UserName == account).Select(s => s.JoinYear).SingleAsync()), days);
        var stamps = await api.WithDbAsync(db => db.Problems.Where(p => p.ID == problemId).Select(p => new { p.CreatedAt, p.UpdatedAt }).SingleAsync());
        Assert.Equal(stamps.CreatedAt, stamps.UpdatedAt);
        Assert.InRange(stamps.CreatedAt, from, to);         // 400 days ahead: not the machine's clock

        var link = await trainer.PutAsJsonAsync($"/Contest/{(await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2))).ContestId}", new { groupId });
        Assert.Equal(HttpStatusCode.OK, link.StatusCode);
        Assert.Contains(await api.WithDbAsync(db => db.GroupContests.Where(g => g.GroupId == groupId).Select(g => g.AddDate).SingleAsync()), days.Append(DateOnly.FromDateTime(F.Clock.UtcNow)));
    }

    [Fact]
    public void Storage_link_expiry_is_computed_from_the_application_clock()
    {
        var fixedTime = new FixedTime(new DateTimeOffset(2031, 3, 4, 23, 59, 0, TimeSpan.Zero));
        var expires = S3Service.ExpiresAt(fixedTime, TimeSpan.FromMinutes(5));
        Assert.Equal(new DateTime(2031, 3, 5, 0, 4, 0, DateTimeKind.Utc), expires);
        Assert.Equal(DateTimeKind.Utc, expires.Kind);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
