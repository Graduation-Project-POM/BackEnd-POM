using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Core.Entities;

namespace MIO2.Tests.Infrastructure;

public sealed record TestUser(int UserId, string UserName, string Email, Role Role, int? StudentId, int? TrainerId);

public sealed record TestContest(int ContestId, int GroupId, int ProblemId);

/// <summary>Creates synthetic data directly in the test database and signs users in.</summary>
public sealed class TestData(PmoApiFactory factory)
{
    // Argon2 is deliberately slow; hash the shared test password once per run.
    private static readonly Lazy<(byte[] Hash, byte[] Salt)> PasswordHash = new(() =>
    {
        Security.CreatePasswordHash(TestSecrets.UserPassword, out var hash, out var salt);
        return (hash, salt);
    });

    private int _sequence;

    private string Unique(string prefix) =>
        $"{prefix}{Interlocked.Increment(ref _sequence)}x{Guid.NewGuid():N}"[..24];

    private async Task<T> Db<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <param name="verified">The synthetic owner "confirmed" the address (the normal case for a usable account).</param>
    /// <param name="exempt">A legacy account from before verification existed: usable, never verified.</param>
    public async Task<TestUser> CreateUserAsync(Role role, bool accepted = true, bool active = true, bool withProfile = true,
        bool verified = true, bool exempt = false)
    {
        var name = Unique(role.ToString().ToLowerInvariant());
        return await Db(async db =>
        {
            var now = factory.Clock.UtcNow;
            var user = new User
            {
                FirstName = "Test",
                LastName = name,
                Email = $"{name}@example.test",
                UserName = name,
                PasswordHash = PasswordHash.Value.Hash,
                PasswordSalt = PasswordHash.Value.Salt,
                ProfileImageUrl = "",
                PhoneNumber = "+9705" + Random.Shared.NextInt64(10_000_000, 99_999_999) + Interlocked.Increment(ref _sequence),
                IsActive = active,
                EmailVerifiedAt = verified ? now : null,
                EmailVerificationExempt = exempt,
                CreatedAt = now,
                LastUpdatedAt = now,
                RoleID = role,
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();

            int? studentId = null, trainerId = null;
            if (withProfile && role == Role.Student)
            {
                var student = new Student
                {
                    UserId = user.Id, GradeLevel = "10", City = "Testville", SchoolName = "Synthetic School",
                    NationalId = "900000001", IsAccepted = accepted, JoinYear = DateOnly.FromDateTime(now),
                };
                db.Students.Add(student);
                await db.SaveChangesAsync();
                studentId = student.Id;
            }
            else if (withProfile && role == Role.Trainer)
            {
                var trainer = new Trainer { UserId = user.Id, Specialization = "Testing", IsAccepted = accepted };
                db.Trainers.Add(trainer);
                await db.SaveChangesAsync();
                trainerId = trainer.Id;
            }

            return new TestUser(user.Id, user.UserName, user.Email, role, studentId, trainerId);
        });
    }

    public Task<int> CreateGroupAsync(TestUser? trainer, params TestUser[] students) => Db(async db =>
    {
        var today = DateOnly.FromDateTime(factory.Clock.UtcNow);   // entities have no date initializers (BUG-20)
        var group = new Group { Name = Unique("group"), TrainerId = trainer?.TrainerId, StartDate = today };
        db.Groups.Add(group);
        await db.SaveChangesAsync();
        foreach (var student in students)
            db.GroupStudents.Add(new GroupStudent { GroupId = group.Id, StudentId = student.StudentId!.Value, JoinDate = today });
        await db.SaveChangesAsync();
        return group.Id;
    });

    public Task<int> CreateProblemAsync(
        TestUser? owner, bool published = true, bool bankProblem = true, bool bankVisible = true, int points = 100,
        bool deleted = false) =>
        Db(async db =>
        {
            var problem = new Problem
            {
                Title = Unique("problem"),
                Statement = "SECRET-STATEMENT " + Guid.NewGuid().ToString("N"),
                Topic = "Testing",
                Difficulty = Difficulty.Medium,
                IsPublished = published,
                IsBankProblem = bankProblem,
                IsBankVisible = bankVisible,
                Points = points,
                TrainerID = owner?.TrainerId,
                IsDeleted = deleted,
                DeletedAt = deleted ? factory.Clock.UtcNow : null,
                CreatedAt = factory.Clock.UtcNow,
                UpdatedAt = factory.Clock.UtcNow,
            };
            db.Problems.Add(problem);
            await db.SaveChangesAsync();
            return problem.ID;
        });

    /// <summary>A contest owned by <paramref name="trainer"/>, linked to a new group of the given students.</summary>
    public async Task<TestContest> CreateContestAsync(
        TestUser trainer, TimeSpan startsIn, TimeSpan endsIn,
        ContestStatus status = ContestStatus.Upcoming, int? problemId = null, params TestUser[] students)
    {
        var groupId = await CreateGroupAsync(trainer, students);
        var pid = problemId ?? await CreateProblemAsync(trainer);
        var contestId = await Db(async db =>
        {
            var now = factory.Clock.UtcNow;
            var problem = await db.Problems.FindAsync(pid);
            var contest = new Contest
            {
                Title = Unique("contest"),
                TrainerId = trainer.TrainerId,
                Status = status,
                StartAt = now + startsIn,
                EndAt = now + endsIn,
            };
            contest.Problems.Add(problem!);
            db.Contests.Add(contest);
            db.GroupContests.Add(new GroupContest { GroupId = groupId, Contest = contest, AddDate = DateOnly.FromDateTime(now) });
            await db.SaveChangesAsync();
            return contest.Id;
        });
        return new TestContest(contestId, groupId, pid);
    }

    public Task<int> AddContestSubmissionAsync(TestContest contest, TestUser student, string text, int? score = null) =>
        Db(async db =>
        {
            var submission = new ProblemStudent
            {
                ContestId = contest.ContestId, ProblemId = contest.ProblemId, StudentId = student.StudentId!.Value,
                SubmittedSolutionText = text, SubmittedAt = factory.Clock.UtcNow, Score = score,
                GradedAt = score is null ? null : factory.Clock.UtcNow,
            };
            db.ProblemStudents.Add(submission);
            await db.SaveChangesAsync();
            return submission.Id;
        });

    public Task<int> AddBankSubmissionAsync(int problemId, TestUser student, string text, bool published = true) =>
        Db(async db =>
        {
            var submission = new ProblemBankSubmission
            {
                ProblemId = problemId, StudentId = student.StudentId!.Value, SolutionText = text,
                SubmittedAt = factory.Clock.UtcNow, IsPublished = published,
            };
            db.ProblemBankSubmissions.Add(submission);
            await db.SaveChangesAsync();
            return submission.Id;
        });

    // ── Signing in ────────────────────────────────────────────────────────

    public async Task<HttpResponseMessage> LoginRawAsync(string userName, string password)
    {
        var client = factory.CreateApiClient();
        return await client.PostAsJsonAsync("/Auth/auth", new { userName, password });
    }

    public async Task<JsonElement> LoginAsync(TestUser user)
    {
        var response = await LoginRawAsync(user.UserName, TestSecrets.UserPassword);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Login failed for a synthetic {user.Role}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.ReadJsonAsync();
    }

    /// <summary>An HTTP client signed in as the user (through the real login endpoint).</summary>
    public async Task<HttpClient> ClientForAsync(TestUser user)
    {
        var login = await LoginAsync(user);
        var client = factory.CreateApiClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());
        return client;
    }

    public HttpClient AnonymousClient() => factory.CreateApiClient();
}

public static class HttpTestExtensions
{
    public static async Task<JsonElement> ReadJsonAsync(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>The API error code ({ status, code, message }), or null when the body has none.</summary>
    public static async Task<string?> ErrorCodeAsync(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("code", out var code)
                ? code.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Marks a test that pins behaviour the audit classified as a defect.</summary>
public static class KnownDefect
{
    public const string Trait = "KnownDefect";
}
