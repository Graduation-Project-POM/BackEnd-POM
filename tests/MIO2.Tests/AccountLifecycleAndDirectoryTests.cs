using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>SEC-12, SEC-16, SEC-11, BUG-08, OD-30: who may sign in, and when a role may change.</summary>
[Collection(ApiCollection.Name)]
public class AccountLifecycleTests(ApiFixture api)
{
    private async Task<Dictionary<string, object?>> AdminEditAsync(TestUser user)
    {
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        return new Dictionary<string, object?>
        {
            ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName,
            ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = row.ProfileImageUrl,
        };
    }

    private async Task<HttpResponseMessage> ChangeRoleAsync(HttpClient admin, TestUser user, Role role)
    {
        var payload = await AdminEditAsync(user);
        payload["roleID"] = (int)role;
        return await admin.PutAsJsonAsync($"/User/{user.UserId}", payload);
    }

    private Task<Role> RoleOfAsync(TestUser user) =>
        api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.RoleID).SingleAsync());

    private async Task<HttpClient> AdminAsync() => await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

    [Theory]
    [InlineData(Role.Student)]
    [InlineData(Role.Trainer)]
    public async Task Account_without_the_profile_its_role_needs_cannot_sign_in_and_is_not_repaired(Role role)
    {
        var user = await api.Data.CreateUserAsync(role, withProfile: false);

        var response = await api.Data.LoginRawAsync(user.UserName, TestSecrets.UserPassword);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("ACCOUNT_INCOMPLETE", await response.ErrorCodeAsync());
        Assert.DoesNotContain("accessToken", await response.Content.ReadAsStringAsync());
        Assert.False(await api.WithDbAsync(async db =>
            await db.Students.AnyAsync(s => s.UserId == user.UserId) || await db.Trainers.AnyAsync(t => t.UserId == user.UserId)));
    }

    [Fact]
    public async Task Wrong_password_never_reveals_whether_the_account_is_pending_or_incomplete()
    {
        var pending = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var incomplete = await api.Data.CreateUserAsync(Role.Student, withProfile: false);

        foreach (var user in new[] { pending, incomplete })
        {
            var response = await api.Data.LoginRawAsync(user.UserName, "not-the-password");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("INVALID_CREDENTIALS", await response.ErrorCodeAsync());
        }
    }

    [Fact]
    public async Task Student_whose_acceptance_is_withdrawn_cannot_renew_the_session()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var login = await api.Data.LoginAsync(student);
        await api.WithDbAsync(db => db.Students.Where(s => s.Id == student.StudentId).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsAccepted, false)));

        var refresh = await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = login.GetProperty("refreshToken").GetString() });

        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        Assert.Equal("ACCOUNT_PENDING", await refresh.ErrorCodeAsync());
        Assert.Equal("ACCOUNT_PENDING", await (await api.Data.LoginRawAsync(student.UserName, TestSecrets.UserPassword)).ErrorCodeAsync());
    }

    [Fact]
    public async Task Unsupported_role_values_are_rejected_on_create_and_update()
    {
        var admin = await AdminAsync();
        var student = await api.Data.CreateUserAsync(Role.Student);
        var before = await api.WithDbAsync(db => db.Users.CountAsync());

        var create = await admin.PostAsJsonAsync("/User", new
        {
            firstName = "Synthetic", lastName = "Person", email = $"{Guid.NewGuid():N}@example.test",
            profileImageUrl = "", password = "A-synthetic-Passw0rd", roleID = 7,
        });
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal("INVALID_ROLE", await create.ErrorCodeAsync());
        Assert.Equal(before, await api.WithDbAsync(db => db.Users.CountAsync()));

        var payload = await AdminEditAsync(student);
        payload["roleID"] = 7;
        var update = await admin.PutAsJsonAsync($"/User/{student.UserId}", payload);
        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        Assert.Equal("INVALID_ROLE", await update.ErrorCodeAsync());
        Assert.Equal(Role.Student, await RoleOfAsync(student));
    }

    [Fact]
    public async Task Public_registration_creates_only_pending_students()
    {
        var anonymous = api.Data.AnonymousClient();
        object Body(int role) => new
        {
            firstName = "Synthetic", lastName = "Applicant", email = $"{Guid.NewGuid():N}@example.test",
            userName = "u" + Guid.NewGuid().ToString("N")[..12], profileImageUrl = "", password = "A-synthetic-Passw0rd", roleID = role,
        };

        foreach (var role in new[] { Role.Trainer, Role.Admin })
            Assert.Equal("INVALID_ROLE", await (await anonymous.PostAsJsonAsync("/User/register", Body((int)role))).ErrorCodeAsync());

        var usersBefore = await api.WithDbAsync(db => db.Users.MaxAsync(u => u.Id));
        var registered = await anonymous.PostAsJsonAsync("/User/register", Body((int)Role.Student));
        Assert.True(registered.IsSuccessStatusCode, $"register -> {(int)registered.StatusCode}");
        // The answer no longer carries the new id (OD-59); the account is found in the data.
        Assert.False((await registered.ReadJsonAsync()).TryGetProperty("userId", out _));
        var userId = await api.WithDbAsync(db => db.Users.Where(u => u.Id > usersBefore && u.FirstName == "Synthetic" && u.LastName == "Applicant").MaxAsync(u => u.Id));
        Assert.False(await api.WithDbAsync(db => db.Students.Where(s => s.UserId == userId).Select(s => s.IsAccepted).SingleAsync()));
    }

    [Fact]
    public async Task Student_role_cannot_change_while_the_student_has_memberships_submissions_or_enrollments()
    {
        var admin = await AdminAsync();
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);

        var member = await api.Data.CreateUserAsync(Role.Student);
        await api.Data.CreateGroupAsync(trainer, member);

        var bankSolver = await api.Data.CreateUserAsync(Role.Student);
        await api.Data.AddBankSubmissionAsync(await api.Data.CreateProblemAsync(trainer), bankSolver, "x");

        var contestant = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        await api.Data.AddContestSubmissionAsync(contest, contestant, "x", score: 3);

        var enrolled = await api.Data.CreateUserAsync(Role.Student);
        await api.WithDbAsync(async db =>
        {
            db.ContestStudents.Add(new ContestStudent { ContestId = contest.ContestId, StudentId = enrolled.StudentId!.Value });
            await db.SaveChangesAsync();
        });

        foreach (var student in new[] { member, bankSolver, contestant, enrolled })
        {
            var response = await ChangeRoleAsync(admin, student, Role.Trainer);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("ROLE_CHANGE_BLOCKED", await response.ErrorCodeAsync());
            Assert.DoesNotContain(student.Email, await response.Content.ReadAsStringAsync());
            Assert.Equal(Role.Student, await RoleOfAsync(student));
            Assert.False(await api.WithDbAsync(db => db.Trainers.AnyAsync(t => t.UserId == student.UserId)));
        }

        // Nothing was removed to make a change possible.
        Assert.Equal(3, await api.WithDbAsync(db => db.ProblemStudents.Where(x => x.StudentId == contestant.StudentId).Select(x => x.Score).SingleAsync()));
        Assert.True(await api.WithDbAsync(db => db.GroupStudents.AnyAsync(x => x.StudentId == member.StudentId)));
    }

    [Fact]
    public async Task Trainer_role_cannot_change_while_the_trainer_has_groups_contests_or_problems()
    {
        var admin = await AdminAsync();

        var groupLeader = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(groupLeader);

        var author = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(author);

        var organiser = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(organiser, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: problemId);
        // Leave the organiser with the contest only: its group goes to someone else.
        await api.WithDbAsync(db => db.Groups.Where(g => g.Id == contest.GroupId).ExecuteUpdateAsync(u => u.SetProperty(g => g.TrainerId, groupLeader.TrainerId)));

        foreach (var trainer in new[] { groupLeader, author, organiser })
        {
            foreach (var target in new[] { Role.Student, Role.Admin })
            {
                var response = await ChangeRoleAsync(admin, trainer, target);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal("ROLE_CHANGE_BLOCKED", await response.ErrorCodeAsync());
            }
            Assert.Equal(Role.Trainer, await RoleOfAsync(trainer));
        }

        Assert.Equal(groupLeader.TrainerId, await api.WithDbAsync(db => db.Groups.Where(g => g.Id == groupId).Select(g => g.TrainerId).SingleAsync()));
        Assert.Equal(author.TrainerId, await api.WithDbAsync(db => db.Problems.Where(p => p.ID == problemId).Select(p => p.TrainerID).SingleAsync()));
        Assert.Equal(organiser.TrainerId, await api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).Select(c => c.TrainerId).SingleAsync()));
    }

    [Fact]
    public async Task Permitted_role_change_is_consistent_and_ends_the_old_sign_in()
    {
        var admin = await AdminAsync();
        var user = await api.Data.CreateUserAsync(Role.Student);
        var oldLogin = await api.Data.LoginAsync(user);
        var oldClient = await api.Data.ClientForAsync(user);
        Assert.Equal(HttpStatusCode.OK, (await oldClient.GetAsync("/Student/me")).StatusCode);

        var response = await ChangeRoleAsync(admin, user, Role.Trainer);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Role.Trainer, await RoleOfAsync(user));
        // The new role has its profile; the old profile row is kept, not destroyed.
        Assert.True(await api.WithDbAsync(db => db.Trainers.AnyAsync(t => t.UserId == user.UserId && t.IsAccepted)));
        Assert.True(await api.WithDbAsync(db => db.Students.AnyAsync(s => s.Id == user.StudentId)));

        // The token issued for the old role is refused at once, on every kind of route.
        Assert.Equal(HttpStatusCode.Unauthorized, (await oldClient.GetAsync("/Student/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await oldClient.GetAsync("/api/Problems")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = oldLogin.GetProperty("refreshToken").GetString() })).StatusCode);

        // A new sign-in carries the new role and no longer the old permissions.
        var newLogin = await api.Data.LoginAsync(user);
        Assert.Equal("Trainer", newLogin.GetProperty("role").GetString());
        var newClient = await api.Data.ClientForAsync(user);
        Assert.Equal(HttpStatusCode.Forbidden, (await newClient.GetAsync("/Student/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await newClient.GetAsync("/Trainer/me")).StatusCode);

        // The former student account is no longer in the trainer-facing student directory.
        var directory = await (await newClient.GetAsync("/Student/accepted")).ReadJsonAsync();
        Assert.DoesNotContain(directory.EnumerateArray(), s => s.GetProperty("id").GetInt32() == user.StudentId);
    }

    [Fact]
    public async Task Only_an_admin_can_change_roles_and_never_their_own()
    {
        var target = await api.Data.CreateUserAsync(Role.Student);
        var payload = await AdminEditAsync(target);
        payload["roleID"] = (int)Role.Admin;

        foreach (var role in new[] { Role.Student, Role.Trainer })
        {
            var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(role));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/User/{target.UserId}", payload)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().PutAsJsonAsync($"/User/{target.UserId}", payload)).StatusCode);

        // A student cannot promote themself through their own profile update either.
        var self = await api.Data.ClientForAsync(target);
        Assert.True((await self.PutAsJsonAsync("/User/me", payload)).IsSuccessStatusCode);
        Assert.Equal(Role.Student, await RoleOfAsync(target));

        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var ownChange = await ChangeRoleAsync(await api.Data.ClientForAsync(adminUser), adminUser, Role.Trainer);
        Assert.Equal("CANNOT_CHANGE_OWN_ACCESS", await ownChange.ErrorCodeAsync());
        Assert.Equal(Role.Admin, await RoleOfAsync(adminUser));
    }

    [Fact]
    public async Task Role_change_that_fails_for_another_reason_changes_nothing()
    {
        var admin = await AdminAsync();
        var user = await api.Data.CreateUserAsync(Role.Student);
        var other = await api.Data.CreateUserAsync(Role.Student);
        var payload = await AdminEditAsync(user);
        payload["roleID"] = (int)Role.Trainer;
        payload["firstName"] = "Renamed";
        payload["userName"] = other.UserName;   // already taken

        var response = await admin.PutAsJsonAsync($"/User/{user.UserId}", payload);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(Role.Student, await RoleOfAsync(user));
        Assert.Equal("Test", await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.FirstName).SingleAsync()));
        Assert.False(await api.WithDbAsync(db => db.Trainers.AnyAsync(t => t.UserId == user.UserId)));
    }

    [Fact]
    public async Task Deactivation_takes_effect_on_the_next_request_and_blocks_sign_in_and_renewal()
    {
        var admin = await AdminAsync();
        var user = await api.Data.CreateUserAsync(Role.Trainer);
        var login = await api.Data.LoginAsync(user);
        var client = await api.Data.ClientForAsync(user);
        var payload = await AdminEditAsync(user);
        payload["isActive"] = false;

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{user.UserId}", payload)).StatusCode);

        var refused = await client.GetAsync("/api/Problems");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal("ACCOUNT_INACTIVE", await refused.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = login.GetProperty("refreshToken").GetString() })).StatusCode);
        Assert.Equal("ACCOUNT_INACTIVE", await (await api.Data.LoginRawAsync(user.UserName, TestSecrets.UserPassword)).ErrorCodeAsync());
    }
}

/// <summary>OD-43, OD-44, OD-48: what trainers see of students, and what students see of trainers.</summary>
[Collection(ApiCollection.Name)]
public class DirectoryScopeTests(ApiFixture api)
{
    private sealed record Scenario(TestUser Trainer, TestUser Mine, TestUser Other, TestUser Pending, int GroupId, TestContest OtherContest);

    private async Task<Scenario> ArrangeAsync()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var otherTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var mine = await api.Data.CreateUserAsync(Role.Student);
        var other = await api.Data.CreateUserAsync(Role.Student);
        var pending = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var groupId = await api.Data.CreateGroupAsync(trainer, mine);
        var otherContest = await api.Data.CreateContestAsync(otherTrainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: [other, mine]);
        await api.Data.AddContestSubmissionAsync(otherContest, other, "x", score: 9);
        return new Scenario(trainer, mine, other, pending, groupId, otherContest);
    }

    private static void AssertDirectoryRecord(JsonElement record, TestUser student, bool withDetail)
    {
        // Approved for every accepted student: name, username, grade level, school, governorate, status.
        var user = record.GetProperty("basicUser");
        Assert.Equal("Test", user.GetProperty("firstName").GetString());
        Assert.Equal(student.UserName, user.GetProperty("userName").GetString());
        Assert.Equal("10", record.GetProperty("gradeLevel").GetString());
        Assert.Equal("Synthetic School", record.GetProperty("schoolName").GetString());
        Assert.Equal("Testville", record.GetProperty("city").GetString());
        Assert.True(record.GetProperty("isAccepted").GetBoolean());

        // Never for a trainer.
        Assert.Equal(JsonValueKind.Null, record.GetProperty("nationalId").ValueKind);
        Assert.Equal(JsonValueKind.Null, user.GetProperty("email").ValueKind);
        Assert.Equal(JsonValueKind.Null, user.GetProperty("phoneNumber").ValueKind);

        // Results only for students of the trainer's own groups.
        Assert.Equal(withDetail, record.GetProperty("problemSolved").ValueKind != JsonValueKind.Null);
        Assert.Equal(withDetail, record.GetProperty("score").ValueKind != JsonValueKind.Null);
        Assert.Equal(withDetail, record.GetProperty("joinYear").ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task Trainer_gets_the_directory_record_of_every_accepted_student_and_results_only_for_own_groups()
    {
        var s = await ArrangeAsync();
        var trainer = await api.Data.ClientForAsync(s.Trainer);

        var lists = new Dictionary<string, JsonElement>
        {
            ["accepted"] = await (await trainer.GetAsync("/Student/accepted")).ReadJsonAsync(),
            ["city"] = await (await trainer.GetAsync("/Student/city/Testville")).ReadJsonAsync(),
            ["batch"] = (await (await trainer.PostAsJsonAsync("/Student/batch",
                new { ids = new[] { s.Mine.StudentId, s.Other.StudentId, s.Pending.StudentId } })).ReadJsonAsync()).GetProperty("students"),
        };

        foreach (var (name, list) in lists)
        {
            JsonElement Row(TestUser u) => list.EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == u.StudentId);
            AssertDirectoryRecord(Row(s.Mine), s.Mine, withDetail: true);
            AssertDirectoryRecord(Row(s.Other), s.Other, withDetail: false);
            // The directory holds accepted students only.
            Assert.True(list.EnumerateArray().All(x => x.GetProperty("id").GetInt32() != s.Pending.StudentId), name);
        }

        // Direct-id access follows the same rules.
        AssertDirectoryRecord(await (await trainer.GetAsync($"/Student/{s.Mine.StudentId}")).ReadJsonAsync(), s.Mine, withDetail: true);
        var unrelated = await (await trainer.GetAsync($"/Student/{s.Other.StudentId}")).ReadJsonAsync();
        AssertDirectoryRecord(unrelated, s.Other, withDetail: false);
        Assert.Equal(JsonValueKind.Null, unrelated.GetProperty("totalPoints").ValueKind);
        Assert.Equal(JsonValueKind.Null, unrelated.GetProperty("rank").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await trainer.GetAsync($"/Student/{s.Pending.StudentId}")).StatusCode);
    }

    [Fact]
    public async Task Admin_and_the_student_keep_full_access()
    {
        var s = await ArrangeAsync();
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        foreach (var client in new[] { admin, await api.Data.ClientForAsync(s.Other) })
        {
            var record = await (await client.GetAsync($"/Student/{s.Other.StudentId}")).ReadJsonAsync();
            Assert.Equal(s.Other.Email, record.GetProperty("basicUser").GetProperty("email").GetString());
            Assert.Equal(JsonValueKind.Number, record.GetProperty("problemSolved").ValueKind);
            Assert.Equal(JsonValueKind.Number, record.GetProperty("rank").ValueKind);
        }
        // An admin still sees pending students.
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/Student/{s.Pending.StudentId}")).StatusCode);
    }

    [Fact]
    public async Task Contests_of_a_student_are_shown_to_the_student_admins_and_the_trainer_of_their_group_only()
    {
        var s = await ArrangeAsync();
        // The trainer's own group gets a contest too; "mine" is also in the other trainer's contest.
        var ownContest = await api.Data.CreateContestAsync(s.Trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), students: s.Mine);
        var route = $"/Group/student/{s.Mine.StudentId}/contests";
        static int[] Ids(JsonElement list) => list.EnumerateArray().Select(c => c.GetProperty("contestId").GetInt32()).OrderBy(i => i).ToArray();
        var both = new[] { s.OtherContest.ContestId, ownContest.ContestId }.OrderBy(i => i).ToArray();

        // The student themself and an admin: everything.
        Assert.Equal(both, Ids(await (await (await api.Data.ClientForAsync(s.Mine)).GetAsync(route)).ReadJsonAsync()));
        Assert.Equal(both, Ids(await (await (await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin))).GetAsync(route)).ReadJsonAsync()));

        // The trainer: only the contests of their own groups.
        Assert.Equal([ownContest.ContestId], Ids(await (await (await api.Data.ClientForAsync(s.Trainer)).GetAsync(route)).ReadJsonAsync()));

        // Another student, and a trainer who leads none of the student's groups: refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await (await api.Data.ClientForAsync(s.Other)).GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await api.Data.ClientForAsync(s.Trainer)).GetAsync($"/Group/student/{s.Other.StudentId}/contests")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer))).GetAsync(route)).StatusCode);
    }

    [Fact]
    public async Task Student_never_receives_the_trainers_email_or_phone()
    {
        var s = await ArrangeAsync();
        var student = await api.Data.ClientForAsync(s.Mine);
        var trainerPhone = await api.WithDbAsync(db => db.Users.Where(u => u.Id == s.Trainer.UserId).Select(u => u.PhoneNumber!).SingleAsync());

        foreach (var route in new[] { "/Group/my", $"/Trainer/{s.Trainer.TrainerId}", $"/Group/{s.GroupId}/contests", $"/Group/{s.GroupId}/students" })
        {
            var response = await student.GetAsync(route);
            Assert.True(response.IsSuccessStatusCode, $"{route} -> {(int)response.StatusCode}");
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(s.Trainer.Email, text);
            Assert.DoesNotContain(trainerPhone, text);
        }

        // Basic trainer information is still there.
        var group = (await (await student.GetAsync("/Group/my")).ReadJsonAsync()).EnumerateArray().Single(g => g.GetProperty("id").GetInt32() == s.GroupId);
        Assert.StartsWith("Test", group.GetProperty("trainerName").GetString());
        Assert.Equal(JsonValueKind.Null, group.GetProperty("trainerEmail").ValueKind);
        var profile = await (await student.GetAsync($"/Trainer/{s.Trainer.TrainerId}")).ReadJsonAsync();
        Assert.Equal(s.Trainer.UserName, profile.GetProperty("basicUser").GetProperty("userName").GetString());

        // The trainer themself and an admin still see the address.
        foreach (var client in new[] { await api.Data.ClientForAsync(s.Trainer), await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin)) })
        {
            Assert.Equal(s.Trainer.Email, (await (await client.GetAsync($"/Group/{s.GroupId}")).ReadJsonAsync()).GetProperty("trainerEmail").GetString());
            Assert.Equal(s.Trainer.Email,
                (await (await client.GetAsync($"/Trainer/{s.Trainer.TrainerId}")).ReadJsonAsync()).GetProperty("basicUser").GetProperty("email").GetString());
        }
    }
}

/// <summary>OD-45, OD-46, OD-47: archiving with history, and the defaults of a new version.</summary>
[Collection(ApiCollection.Name)]
public class HistoricalArchiveTests(ApiFixture api)
{
    [Theory]
    [InlineData(false)]  // ended
    [InlineData(true)]   // cancelled after its start
    public async Task Group_whose_contests_have_history_cannot_be_deleted(bool cancelAfterStart)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = cancelAfterStart
            ? await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student)
            : await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var submissionId = await api.Data.AddContestSubmissionAsync(contest, student, "kept", score: cancelAfterStart ? null : 5);
        var owner = await api.Data.ClientForAsync(trainer);
        if (cancelAfterStart)
            Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{contest.ContestId}/cancel", null)).StatusCode);

        foreach (var client in new[] { owner, await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin)) })
        {
            var response = await client.DeleteAsync($"/Group/{contest.GroupId}");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("GROUP_HAS_HISTORY", await response.ErrorCodeAsync());
        }

        // Group, membership, link, contest and submission are all exactly as before.
        Assert.True(await api.WithDbAsync(db => db.Groups.AnyAsync(g => g.Id == contest.GroupId && g.TrainerId == trainer.TrainerId)));
        Assert.True(await api.WithDbAsync(db => db.GroupStudents.AnyAsync(gs => gs.GroupId == contest.GroupId && gs.StudentId == student.StudentId)));
        Assert.True(await api.WithDbAsync(db => db.GroupContests.AnyAsync(gc => gc.GroupId == contest.GroupId && gc.ContestId == contest.ContestId)));
        Assert.False(await api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).Select(c => c.IsDeleted).SingleAsync()));
        Assert.True(await api.WithDbAsync(db => db.ProblemStudents.AnyAsync(ps => ps.Id == submissionId)));
    }

    [Fact]
    public async Task Archived_contest_still_counts_as_history_of_its_group()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var owner = await api.Data.ClientForAsync(trainer);
        Assert.True((await owner.DeleteAsync($"/Contest/{contest.ContestId}")).IsSuccessStatusCode);

        Assert.Equal("GROUP_HAS_HISTORY", await (await owner.DeleteAsync($"/Group/{contest.GroupId}")).ErrorCodeAsync());
        Assert.True(await api.WithDbAsync(db => db.GroupContests.AnyAsync(gc => gc.ContestId == contest.ContestId)));
    }

    [Fact]
    public async Task Group_without_history_is_deleted_as_before()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var owner = await api.Data.ClientForAsync(trainer);
        var empty = await api.Data.CreateGroupAsync(trainer);
        var upcoming = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var cancelledEarly = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{cancelledEarly.ContestId}/cancel", null)).StatusCode);

        foreach (var groupId in new[] { empty, upcoming.GroupId, cancelledEarly.GroupId })
        {
            Assert.True((await owner.DeleteAsync($"/Group/{groupId}")).IsSuccessStatusCode);
            Assert.False(await api.WithDbAsync(db => db.Groups.AnyAsync(g => g.Id == groupId)));
        }
        // Their contests were archived with them, never left visible without a group.
        Assert.True(await api.WithDbAsync(db => db.Contests.Where(c => c.Id == upcoming.ContestId || c.Id == cancelledEarly.ContestId).AllAsync(c => c.IsDeleted)));
    }

    [Fact]
    public async Task Protected_problem_can_be_archived_after_its_contest_and_everything_about_it_is_kept()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var marker = "OWN-ANSWER-" + Guid.NewGuid().ToString("N");
        var submissionId = await api.Data.AddContestSubmissionAsync(contest, student, marker, score: 8);
        var bankId = await api.Data.AddBankSubmissionAsync(contest.ProblemId, student, "bank");
        var commentId = await api.WithDbAsync(async db =>
        {
            var comment = new ProblemComment { ProblemId = contest.ProblemId, UserId = student.UserId, Body = "c", CreatedAt = api.Factory.Clock.UtcNow };
            db.ProblemComments.Add(comment);
            await db.SaveChangesAsync();
            return comment.Id;
        });
        var owner = await api.Data.ClientForAsync(trainer);
        var versionId = (await (await owner.PostAsync($"/api/Problems/{contest.ProblemId}/versions", null)).ReadJsonAsync()).GetProperty("id").GetInt32();
        var before = await api.WithDbAsync(db => db.Problems.AsNoTracking().SingleAsync(p => p.ID == contest.ProblemId));

        Assert.True((await owner.DeleteAsync($"/api/Problems/{contest.ProblemId}")).IsSuccessStatusCode);

        var after = await api.WithDbAsync(db => db.Problems.AsNoTracking().SingleAsync(p => p.ID == contest.ProblemId));
        Assert.True(after.IsDeleted);
        Assert.Equal((before.Title, before.Statement, before.Points, before.IsPublished, before.TrainerID, before.VersionNumber),
            (after.Title, after.Statement, after.Points, after.IsPublished, after.TrainerID, after.VersionNumber));
        Assert.True(await api.WithDbAsync(db => db.Contests.AnyAsync(c => c.Id == contest.ContestId && c.Problems.Any(p => p.ID == contest.ProblemId))));
        Assert.Equal(8, await api.WithDbAsync(db => db.ProblemStudents.Where(x => x.Id == submissionId).Select(x => x.Score).SingleAsync()));
        Assert.True(await api.WithDbAsync(db => db.ProblemBankSubmissions.AnyAsync(x => x.Id == bankId)));
        Assert.True(await api.WithDbAsync(db => db.ProblemComments.AnyAsync(x => x.Id == commentId)));
        Assert.Equal(contest.ProblemId, await api.WithDbAsync(db => db.Problems.Where(p => p.ID == versionId).Select(p => p.OriginProblemId).SingleAsync()));

        // Still protected: it cannot be edited, and it is gone from the active problem list.
        var payload = new { title = "x", statement = "y", difficulty = 1, topic = "t", points = 100, isPublished = true };
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PutAsJsonAsync($"/api/Problems/{contest.ProblemId}", payload)).StatusCode);
        Assert.DoesNotContain((await (await owner.GetAsync("/api/Problems")).ReadJsonAsync()).EnumerateArray(), p => p.GetProperty("id").GetInt32() == contest.ProblemId);

        // The student still reaches their own work and result; staff still reach the submissions.
        var studentClient = await api.Data.ClientForAsync(student);
        Assert.Contains(marker, await (await studentClient.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());
        Assert.Contains(marker, await (await studentClient.GetAsync($"/api/Problems/{contest.ProblemId}/all-solutions")).Content.ReadAsStringAsync());
        Assert.Contains(marker, await (await owner.GetAsync($"/api/Problems/{contest.ProblemId}/submissions?contestId={contest.ContestId}")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Problem_used_by_any_running_contest_cannot_be_archived()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), problemId: problemId);
        await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), problemId: problemId);

        foreach (var client in new[] { await api.Data.ClientForAsync(trainer), await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin)) })
        {
            var response = await client.DeleteAsync($"/api/Problems/{problemId}");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("PROBLEM_IN_RUNNING_CONTEST", await response.ErrorCodeAsync());
        }
        Assert.False(await api.WithDbAsync(db => db.Problems.Where(p => p.ID == problemId).Select(p => p.IsDeleted).SingleAsync()));
    }

    [Fact]
    public async Task Version_defaults_cannot_be_overridden_by_the_request()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var otherTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var response = await admin.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/versions?isPublished=true&trainerId={otherTrainer.TrainerId}", new
        {
            isPublished = true, trainerID = otherTrainer.TrainerId, versionNumber = 9,
            originProblemId = 1, id = contest.ProblemId, title = "overridden", points = 1,
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var versionId = (await response.ReadJsonAsync()).GetProperty("id").GetInt32();
        var (source, version) = await api.WithDbAsync(async db => (
            await db.Problems.AsNoTracking().SingleAsync(p => p.ID == contest.ProblemId),
            await db.Problems.AsNoTracking().SingleAsync(p => p.ID == versionId)));
        Assert.NotEqual(contest.ProblemId, versionId);
        Assert.False(version.IsPublished);
        Assert.Equal(trainer.TrainerId, version.TrainerID);
        Assert.Equal((contest.ProblemId, 2), (version.OriginProblemId, version.VersionNumber));
        Assert.Equal((source.Title, source.Points), (version.Title, version.Points));
        Assert.Equal(0, await api.WithDbAsync(async db =>
            await db.ProblemStudents.CountAsync(x => x.ProblemId == versionId) + await db.ProblemComments.CountAsync(x => x.ProblemId == versionId)));
    }
}
