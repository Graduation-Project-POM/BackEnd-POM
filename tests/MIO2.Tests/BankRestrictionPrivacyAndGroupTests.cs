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

/// <summary>BR-19, D-10, OD-22: problem-bank content of a problem is hidden from a student sitting a contest that uses it.</summary>
[Collection(ApiCollection.Name)]
public class ActiveContestBankRestrictionTests(ApiFixture api)
{
    private const string Code = "RESTRICTED_DURING_CONTEST";

    private sealed record Scenario(
        TestUser Trainer, TestUser Alice, TestUser Carol, TestContest Contest, int ProblemId,
        int AliceBankId, int AliceDraftId, int CarolBankId, int CarolCommentId, int AliceCommentId,
        string AliceMarker, string DraftMarker, string CarolMarker, string CommentMarker);

    /// <summary>
    /// A published bank problem with solutions, a draft and a discussion; Alice is in the
    /// group of a contest that uses it, Carol is not in any contest.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(int startsInHours, int endsInHours)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var carol = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        string Marker(string who) => $"{who}-{Guid.NewGuid():N}";
        var (aliceMarker, draftMarker, carolMarker, commentMarker) = (Marker("ALICE-BANK"), Marker("ALICE-DRAFT"), Marker("CAROL-BANK"), Marker("COMMENT"));
        var aliceBank = await api.Data.AddBankSubmissionAsync(problemId, alice, aliceMarker);
        var aliceDraft = await api.Data.AddBankSubmissionAsync(problemId, alice, draftMarker, published: false);
        var carolBank = await api.Data.AddBankSubmissionAsync(problemId, carol, carolMarker);
        var (carolComment, aliceComment) = await api.WithDbAsync(async db =>
        {
            var root = new ProblemComment { ProblemId = problemId, UserId = carol.UserId, Body = commentMarker, CreatedAt = api.Factory.Clock.UtcNow };
            db.ProblemComments.Add(root);
            await db.SaveChangesAsync();
            var reply = new ProblemComment { ProblemId = problemId, UserId = alice.UserId, ParentCommentId = root.Id, Body = commentMarker + "-REPLY", CreatedAt = api.Factory.Clock.UtcNow };
            db.ProblemComments.Add(reply);
            await db.SaveChangesAsync();
            return (root.Id, reply.Id);
        });
        var contest = await api.Data.CreateContestAsync(
            trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours), problemId: problemId, students: alice);
        return new Scenario(trainer, alice, carol, contest, problemId, aliceBank, aliceDraft, carolBank, carolComment, aliceComment,
            aliceMarker, draftMarker, carolMarker, commentMarker);
    }

    private static string P(Scenario s, string tail = "") => $"/api/Problems/{s.ProblemId}{tail}";

    private Task<(int Bank, int Comments)> CountRecordsAsync(Scenario s) => api.WithDbAsync(async db => (
        await db.ProblemBankSubmissions.CountAsync(x => x.ProblemId == s.ProblemId),
        await db.ProblemComments.CountAsync(x => x.ProblemId == s.ProblemId)));

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string what)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{what} -> {(int)response.StatusCode}");
        Assert.Equal(Code, await response.ErrorCodeAsync());
    }

    /// <summary>Every way Alice could read or change bank content of the problem is closed.</summary>
    private async Task AssertRestrictedAsync(Scenario s, HttpClient alice)
    {
        var markers = new[] { s.AliceMarker, s.DraftMarker, s.CarolMarker, s.CommentMarker };

        // Bank-only reads and every write are refused outright.
        await AssertRefusedAsync(await alice.GetAsync(P(s, "/bank-submissions")), "bank-submissions");
        await AssertRefusedAsync(await alice.GetAsync(P(s, "/bank/my-submissions")), "bank/my-submissions");
        await AssertRefusedAsync(await alice.GetAsync(P(s, "/discussion")), "discussion");
        await AssertRefusedAsync(await alice.PostAsJsonAsync(P(s, "/bank-submit"), new { solutionText = "new bank solution" }), "bank-submit");
        await AssertRefusedAsync(await alice.PostAsJsonAsync(P(s, "/discussion"), new { body = "hint?" }), "comment");
        await AssertRefusedAsync(await alice.PostAsJsonAsync(P(s, "/discussion"), new { body = "reply", parentCommentId = s.CarolCommentId }), "reply");
        await AssertRefusedAsync(await alice.PutAsJsonAsync($"/api/Problems/discussion/{s.AliceCommentId}", new { body = "edited" }), "edit comment");
        await AssertRefusedAsync(await alice.DeleteAsync($"/api/Problems/discussion/{s.AliceCommentId}"), "delete comment");
        await AssertRefusedAsync(await alice.DeleteAsync($"/api/Problems/bank-submissions/{s.AliceBankId}"), "delete bank solution");
        await AssertRefusedAsync(await alice.PatchAsJsonAsync($"/api/Problems/bank-submissions/{s.AliceDraftId}/visibility", new { isPublished = true }), "publish draft");
        await AssertRefusedAsync(await alice.PatchAsJsonAsync($"/api/Problems/bank-submissions/{s.AliceBankId}/visibility", new { isPublished = false }), "hide solution");

        // Mixed endpoints still answer (they also carry contest work) but without any bank content.
        foreach (var route in new[]
                 {
                     P(s, "/all-solutions"), P(s, "/my-solutions"), P(s, "/my-drafts"),
                     P(s, "/bank/solutions"), P(s, "/bank/solutions?includeOthers=true"),
                     "/api/Problems/bank/my-submissions", "/api/Problems/my-solutions",
                 })
        {
            var response = await alice.GetAsync(route);
            Assert.True(response.IsSuccessStatusCode, $"{route} -> {(int)response.StatusCode}");
            var text = await response.Content.ReadAsStringAsync();
            Assert.All(markers, marker => Assert.DoesNotContain(marker, text));
        }

        foreach (var route in new[] { P(s, "/all-solutions"), P(s, "/my-solutions"), P(s, "/my-drafts"), P(s, "/bank/solutions?includeOthers=true") })
            Assert.True((await (await alice.GetAsync(route)).ReadJsonAsync()).GetProperty("bankRestricted").GetBoolean(), route);

        // The statement itself stays available, flagged as restricted.
        var details = await (await alice.GetAsync(P(s))).ReadJsonAsync();
        Assert.True(details.GetProperty("bankRestricted").GetBoolean());
        Assert.StartsWith("SECRET-STATEMENT", details.GetProperty("statement").GetString());
        Assert.True((await (await alice.GetAsync("/api/Problems")).ReadJsonAsync()).EnumerateArray()
            .Single(p => p.GetProperty("id").GetInt32() == s.ProblemId).GetProperty("bankRestricted").GetBoolean());
    }

    /// <summary>Normal problem-bank access: everything published is readable, own work is manageable.</summary>
    private async Task AssertUnrestrictedAsync(Scenario s, HttpClient student, string ownMarker, string othersMarker)
    {
        var list = await student.GetAsync(P(s, "/bank-submissions"));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listed = await list.Content.ReadAsStringAsync();
        Assert.Contains(ownMarker, listed);
        Assert.Contains(othersMarker, listed);
        Assert.Contains(ownMarker, await (await student.GetAsync(P(s, "/bank/my-submissions"))).Content.ReadAsStringAsync());
        Assert.Contains(othersMarker, await (await student.GetAsync(P(s, "/bank/solutions?includeOthers=true"))).Content.ReadAsStringAsync());
        Assert.Contains(s.CommentMarker, await (await student.GetAsync(P(s, "/discussion"))).Content.ReadAsStringAsync());
        Assert.False((await (await student.GetAsync(P(s))).ReadJsonAsync()).GetProperty("bankRestricted").GetBoolean());
        Assert.False((await (await student.GetAsync(P(s, "/all-solutions"))).ReadJsonAsync()).GetProperty("bankRestricted").GetBoolean());
    }

    [Fact]
    public async Task Eligible_student_loses_all_bank_content_of_a_problem_while_its_contest_runs()
    {
        var s = await ArrangeAsync(-1, 1);
        var alice = await api.Data.ClientForAsync(s.Alice);
        var before = await CountRecordsAsync(s);

        await AssertRestrictedAsync(s, alice);

        // Nothing was created, changed or removed by the refused requests.
        Assert.Equal(before, await CountRecordsAsync(s));
        Assert.Equal((true, false), await api.WithDbAsync(async db => (
            await db.ProblemBankSubmissions.Where(x => x.Id == s.AliceBankId).Select(x => x.IsPublished).SingleAsync(),
            await db.ProblemBankSubmissions.Where(x => x.Id == s.AliceDraftId).Select(x => x.IsPublished).SingleAsync())));
    }

    [Fact]
    public async Task Contest_submission_stays_available_during_the_restriction()
    {
        var s = await ArrangeAsync(-1, 1);
        var alice = await api.Data.ClientForAsync(s.Alice);
        var marker = "CONTEST-" + Guid.NewGuid().ToString("N");

        var submit = await alice.PostAsJsonAsync(P(s, "/submit"), new { solutionText = marker, contestId = s.Contest.ContestId });

        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        // Her own contest work is still returned by the mixed endpoints.
        Assert.Contains(marker, await (await alice.GetAsync(P(s, "/bank/solutions"))).Content.ReadAsStringAsync());
        Assert.Contains(marker, await (await alice.GetAsync(P(s, "/my-solutions"))).Content.ReadAsStringAsync());
        Assert.Contains(marker, await (await alice.GetAsync($"/Contest/{s.Contest.ContestId}/my-problems")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Students_outside_the_contest_and_staff_keep_normal_access()
    {
        var s = await ArrangeAsync(-1, 1);
        var carol = await api.Data.ClientForAsync(s.Carol);

        await AssertUnrestrictedAsync(s, carol, s.CarolMarker, s.AliceMarker);
        Assert.True((await carol.PostAsJsonAsync(P(s, "/bank-submit"), new { solutionText = "carol again" })).IsSuccessStatusCode);
        Assert.True((await carol.PostAsJsonAsync(P(s, "/discussion"), new { body = "carol comments" })).IsSuccessStatusCode);

        // A student who was removed from the group is no longer eligible, so not restricted.
        var dave = await api.Data.CreateUserAsync(Role.Student);
        await api.Data.AddBankSubmissionAsync(s.ProblemId, dave, "DAVE");
        Assert.Equal(HttpStatusCode.OK, (await (await api.Data.ClientForAsync(dave)).GetAsync(P(s, "/bank-submissions"))).StatusCode);

        foreach (var staff in new[] { s.Trainer, await api.Data.CreateUserAsync(Role.Admin), await api.Data.CreateUserAsync(Role.Trainer) })
        {
            var client = await api.Data.ClientForAsync(staff);
            var listed = await (await client.GetAsync(P(s, "/bank-submissions"))).Content.ReadAsStringAsync();
            Assert.Contains(s.AliceMarker, listed);
            Assert.Contains(s.CommentMarker, await (await client.GetAsync(P(s, "/discussion"))).Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Restriction_applies_only_between_start_and_end()
    {
        var s = await ArrangeAsync(1, 2);
        var alice = await api.Data.ClientForAsync(s.Alice);
        var before = await CountRecordsAsync(s);

        // Upcoming: nothing is restricted yet.
        await AssertUnrestrictedAsync(s, alice, s.AliceMarker, s.CarolMarker);

        // (Access tokens are short-lived, so a new login is needed after moving the clock.)
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(5)))
            await AssertRestrictedAsync(s, await api.Data.ClientForAsync(s.Alice));

        // Ended: access is back and every record is still there.
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(5)))
        {
            alice = await api.Data.ClientForAsync(s.Alice);
            await AssertUnrestrictedAsync(s, alice, s.AliceMarker, s.CarolMarker);
            Assert.Contains(s.DraftMarker, await (await alice.GetAsync(P(s, "/my-drafts"))).Content.ReadAsStringAsync());
            Assert.Equal(before, await CountRecordsAsync(s));
            Assert.True((await alice.PostAsJsonAsync(P(s, "/bank-submit"), new { solutionText = "after the contest" })).IsSuccessStatusCode);
        }
    }

    [Fact]
    public async Task Cancelling_the_contest_lifts_the_restriction()
    {
        var s = await ArrangeAsync(-1, 1);
        var alice = await api.Data.ClientForAsync(s.Alice);
        await AssertRefusedAsync(await alice.GetAsync(P(s, "/bank-submissions")), "before cancel");

        Assert.Equal(HttpStatusCode.OK,
            (await (await api.Data.ClientForAsync(s.Trainer)).PostAsync($"/Contest/{s.Contest.ContestId}/cancel", null)).StatusCode);

        await AssertUnrestrictedAsync(s, alice, s.AliceMarker, s.CarolMarker);
    }

    [Fact]
    public async Task Overlapping_contests_keep_the_restriction_until_the_last_one_is_over()
    {
        var s = await ArrangeAsync(-1, 1);
        var alice = await api.Data.ClientForAsync(s.Alice);
        // A second running contest (two hours long) with the same problem and Alice in its group.
        var second = await api.Data.CreateContestAsync(s.Trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(2), problemId: s.ProblemId, students: s.Alice);
        var trainer = await api.Data.ClientForAsync(s.Trainer);

        // Cancelling the first one is not enough.
        Assert.Equal(HttpStatusCode.OK, (await trainer.PostAsync($"/Contest/{s.Contest.ContestId}/cancel", null)).StatusCode);
        await AssertRestrictedAsync(s, alice);

        // Still restricted after the first one's original end …
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(5)))
            await AssertRefusedAsync(await (await api.Data.ClientForAsync(s.Alice)).GetAsync(P(s, "/bank-submissions")), "second still running");

        // … and free once the second one has ended.
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(5)))
            await AssertUnrestrictedAsync(s, await api.Data.ClientForAsync(s.Alice), s.AliceMarker, s.CarolMarker);
        Assert.NotEqual(s.Contest.ContestId, second.ContestId);
    }

    [Fact]
    public async Task Group_member_who_is_not_eligible_for_the_contest_is_not_restricted_by_it()
    {
        // The restriction follows eligibility. A member whose acceptance was withdrawn
        // cannot take part in the contest, so the contest does not restrict them either.
        var s = await ArrangeAsync(-1, 1);
        var member = await api.Data.CreateUserAsync(Role.Student);
        await api.WithDbAsync(async db =>
        {
            db.GroupStudents.Add(new GroupStudent { GroupId = s.Contest.GroupId, StudentId = member.StudentId!.Value, JoinDate = DateOnly.FromDateTime(api.Factory.Clock.UtcNow) });
            await db.SaveChangesAsync();
        });
        var client = await api.Data.ClientForAsync(member);
        await AssertRefusedAsync(await client.GetAsync(P(s, "/bank-submissions")), "while eligible");

        await api.WithDbAsync(db => db.Students.Where(x => x.Id == member.StudentId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsAccepted, false)));

        var response = await client.GetAsync(P(s, "/bank-submissions"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

/// <summary>OD-12: trainers work with names and results, never with contact or identity data.</summary>
[Collection(ApiCollection.Name)]
public class TrainerStudentPrivacyTests(ApiFixture api)
{
    private static readonly string[] ForbiddenKeys =
        ["passwordhash", "passwordsalt", "refreshtoken", "refreshtokenexpirytime", "securitystamp", "password"];

    private static void AssertNoSensitiveData(JsonElement element, TestUser student, string route)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var name = property.Name.ToLowerInvariant();
                    Assert.False(ForbiddenKeys.Contains(name), $"{route}: field '{property.Name}' must never be returned");
                    if (name is "nationalid" or "phonenumber" or "email" or "studentemail")
                        Assert.True(property.Value.ValueKind == JsonValueKind.Null, $"{route}: '{property.Name}' must be empty for a trainer");
                    AssertNoSensitiveData(property.Value, student, route);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) AssertNoSensitiveData(item, student, route);
                break;
            case JsonValueKind.String:
                Assert.NotEqual(student.Email, element.GetString());
                break;
        }
    }

    private sealed record Scenario(TestUser Trainer, TestUser Alice, TestContest Contest, int SubmissionId, string Phone);

    private async Task<Scenario> ArrangeAsync()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: alice);
        var submissionId = await api.Data.AddContestSubmissionAsync(contest, alice, "answer");
        await api.Data.AddBankSubmissionAsync(contest.ProblemId, alice, "bank answer");
        var phone = await api.WithDbAsync(db => db.Users.Where(u => u.Id == alice.UserId).Select(u => u.PhoneNumber!).SingleAsync());
        return new Scenario(trainer, alice, contest, submissionId, phone);
    }

    [Fact]
    public async Task Trainer_receives_only_the_approved_student_fields()
    {
        var s = await ArrangeAsync();
        var trainer = await api.Data.ClientForAsync(s.Trainer);

        var body = await (await trainer.GetAsync($"/Student/{s.Alice.StudentId}")).ReadJsonAsync();

        Assert.Equal(JsonValueKind.Null, body.GetProperty("nationalId").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("basicUser").GetProperty("email").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("basicUser").GetProperty("phoneNumber").ValueKind);
        // Approved: name, grade level, school, governorate, account status, results.
        Assert.Equal("Test", body.GetProperty("basicUser").GetProperty("firstName").GetString());
        Assert.Equal("10", body.GetProperty("gradeLevel").GetString());
        Assert.Equal("Synthetic School", body.GetProperty("schoolName").GetString());
        Assert.Equal("Testville", body.GetProperty("city").GetString());
        Assert.True(body.GetProperty("isAccepted").GetBoolean());
        Assert.True(body.TryGetProperty("problemSolved", out _));
    }

    [Fact]
    public async Task No_trainer_endpoint_returns_a_students_national_id_phone_email_or_credentials()
    {
        var s = await ArrangeAsync();
        var trainer = await api.Data.ClientForAsync(s.Trainer);
        var problem = s.Contest.ProblemId;

        var responses = new Dictionary<string, HttpResponseMessage>
        {
            ["student profile"] = await trainer.GetAsync($"/Student/{s.Alice.StudentId}"),
            ["student directory"] = await trainer.GetAsync("/Student/accepted"),
            ["students by city"] = await trainer.GetAsync("/Student/city/Testville"),
            ["student batch"] = await trainer.PostAsJsonAsync("/Student/batch", new { ids = new[] { s.Alice.StudentId } }),
            ["group members"] = await trainer.GetAsync($"/Group/{s.Contest.GroupId}/students"),
            ["contest participants"] = await trainer.GetAsync($"/Contest/{s.Contest.ContestId}/students"),
            ["leaderboard"] = await trainer.GetAsync($"/Contest/{s.Contest.ContestId}/leaderboard"),
            ["grading list"] = await trainer.GetAsync($"/api/Problems/{problem}/submissions?contestId={s.Contest.ContestId}"),
            ["grade response"] = await trainer.PutAsJsonAsync($"/api/Problems/submissions/{s.SubmissionId}/grade", new { grade = 50, feedback = "ok" }),
            ["bank solutions"] = await trainer.GetAsync($"/api/Problems/{problem}/bank-submissions"),
            ["all solutions"] = await trainer.GetAsync($"/api/Problems/{problem}/all-solutions"),
            ["discussion"] = await trainer.GetAsync($"/api/Problems/{problem}/discussion"),
        };

        foreach (var (route, response) in responses)
        {
            Assert.True(response.IsSuccessStatusCode, $"{route} -> {(int)response.StatusCode}");
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(s.Alice.Email, text);
            Assert.DoesNotContain(s.Phone, text);
            Assert.DoesNotContain("900000001", text);
            AssertNoSensitiveData(await response.ReadJsonAsync(), s.Alice, route);
        }

        // The lists still carry the student, so the check above is not vacuous.
        Assert.Contains((await responses["student directory"].ReadJsonAsync()).EnumerateArray(), x => x.GetProperty("id").GetInt32() == s.Alice.StudentId);
        Assert.Equal(1, (await responses["grading list"].ReadJsonAsync()).GetArrayLength());
        Assert.Equal(1, (await responses["student batch"].ReadJsonAsync()).GetProperty("students").GetArrayLength());
    }

    [Fact]
    public async Task Admin_and_the_student_themself_still_receive_the_personal_data()
    {
        var s = await ArrangeAsync();
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var self = await api.Data.ClientForAsync(s.Alice);

        foreach (var client in new[] { admin, self })
        {
            var body = await (await client.GetAsync($"/Student/{s.Alice.StudentId}")).ReadJsonAsync();
            Assert.Equal("900000001", body.GetProperty("nationalId").GetString());
            Assert.Equal(s.Alice.Email, body.GetProperty("basicUser").GetProperty("email").GetString());
            Assert.Equal(s.Phone, body.GetProperty("basicUser").GetProperty("phoneNumber").GetString());
        }

        var directory = (await (await admin.GetAsync("/Student/accepted")).ReadJsonAsync()).EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == s.Alice.StudentId);
        Assert.Equal(s.Alice.Email, directory.GetProperty("basicUser").GetProperty("email").GetString());
        var grading = await (await admin.GetAsync($"/api/Problems/{s.Contest.ProblemId}/submissions?contestId={s.Contest.ContestId}")).ReadJsonAsync();
        Assert.Equal(s.Alice.Email, grading[0].GetProperty("studentEmail").GetString());
        Assert.Equal("900000001", (await (await self.GetAsync("/Student/me")).ReadJsonAsync()).GetProperty("nationalId").GetString());
    }

    [Fact]
    public async Task Unrelated_trainer_is_refused_where_access_depends_on_the_group_or_contest()
    {
        var s = await ArrangeAsync();
        var stranger = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));

        foreach (var route in new[]
                 {
                     $"/Group/{s.Contest.GroupId}/students",
                     $"/Group/{s.Contest.GroupId}",
                     $"/Contest/{s.Contest.ContestId}/leaderboard",
                     $"/api/Problems/{s.Contest.ProblemId}/submissions?contestId={s.Contest.ContestId}",
                 })
        {
            var response = await stranger.GetAsync(route);
            Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{route} -> {(int)response.StatusCode}");
            Assert.DoesNotContain(s.Alice.Email, await response.Content.ReadAsStringAsync());
        }
    }
}

/// <summary>D-12, OD-33: a trainer moderates comments only on problems they own or manage through a contest.</summary>
[Collection(ApiCollection.Name)]
public class CommentModerationTests(ApiFixture api)
{
    private Task<int> AddCommentAsync(int problemId, TestUser author, int? parent = null) => api.WithDbAsync(async db =>
    {
        var comment = new ProblemComment { ProblemId = problemId, UserId = author.UserId, ParentCommentId = parent, Body = "text", CreatedAt = api.Factory.Clock.UtcNow };
        db.ProblemComments.Add(comment);
        await db.SaveChangesAsync();
        return comment.Id;
    });

    private Task<bool> ExistsAsync(int commentId) => api.WithDbAsync(db => db.ProblemComments.AnyAsync(c => c.Id == commentId));

    private static string Comment(int id) => $"/api/Problems/discussion/{id}";

    [Fact]
    public async Task Unrelated_trainer_cannot_delete_a_comment_and_is_not_offered_the_action()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(owner);
        var commentId = await AddCommentAsync(problemId, student);
        var replyId = await AddCommentAsync(problemId, student, commentId);
        var stranger = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));

        foreach (var id in new[] { commentId, replyId })
        {
            var response = await stranger.DeleteAsync(Comment(id));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("FORBIDDEN", await response.ErrorCodeAsync());
        }
        Assert.True(await ExistsAsync(commentId));
        Assert.True(await ExistsAsync(replyId));

        // They can read the public discussion, but the delete action is not offered.
        var seen = await (await stranger.GetAsync($"/api/Problems/{problemId}/discussion")).ReadJsonAsync();
        Assert.False(seen[0].GetProperty("canDelete").GetBoolean());
        Assert.False(seen[0].GetProperty("replies")[0].GetProperty("canDelete").GetBoolean());
        // Editing someone else's comment is refused for every role.
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PutAsJsonAsync(Comment(commentId), new { body = "rewritten" })).StatusCode);
    }

    [Fact]
    public async Task Problem_owner_contest_manager_admin_and_author_can_delete()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var groupTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(owner);
        // groupTrainer manages a contest that contains the problem without owning the problem.
        await api.Data.CreateContestAsync(groupTrainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: problemId);

        var moderators = new[]
        {
            await api.Data.ClientForAsync(owner),
            await api.Data.ClientForAsync(groupTrainer),
            await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin)),
            await api.Data.ClientForAsync(student),
        };

        foreach (var moderator in moderators)
        {
            var commentId = await AddCommentAsync(problemId, student);
            var seen = (await (await moderator.GetAsync($"/api/Problems/{problemId}/discussion")).ReadJsonAsync()).EnumerateArray()
                .Single(c => c.GetProperty("id").GetInt32() == commentId);
            Assert.True(seen.GetProperty("canDelete").GetBoolean());

            Assert.True((await moderator.DeleteAsync(Comment(commentId))).IsSuccessStatusCode);
            Assert.False(await ExistsAsync(commentId));
        }
    }

    [Fact]
    public async Task Student_cannot_delete_another_students_comment()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var author = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(owner);
        var commentId = await AddCommentAsync(problemId, author);
        var other = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync(Comment(commentId))).StatusCode);
        Assert.True(await ExistsAsync(commentId));
    }

    [Fact]
    public async Task Former_group_trainer_loses_moderation_with_the_group()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var former = await api.Data.CreateUserAsync(Role.Trainer);
        var successor = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(owner);
        var contest = await api.Data.CreateContestAsync(owner, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: problemId);
        await api.WithDbAsync(db => db.Groups.Where(g => g.Id == contest.GroupId).ExecuteUpdateAsync(u => u.SetProperty(g => g.TrainerId, former.TrainerId)));
        var formerClient = await api.Data.ClientForAsync(former);
        var first = await AddCommentAsync(problemId, student);
        Assert.True((await formerClient.DeleteAsync(Comment(first))).IsSuccessStatusCode);

        await api.WithDbAsync(db => db.Groups.Where(g => g.Id == contest.GroupId).ExecuteUpdateAsync(u => u.SetProperty(g => g.TrainerId, successor.TrainerId)));
        var second = await AddCommentAsync(problemId, student);

        Assert.Equal(HttpStatusCode.Forbidden, (await formerClient.DeleteAsync(Comment(second))).StatusCode);
        Assert.True((await (await api.Data.ClientForAsync(successor)).DeleteAsync(Comment(second))).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Comments_of_a_problem_the_caller_cannot_see_are_not_reachable_by_id()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var stranger = await api.Data.CreateUserAsync(Role.Trainer);
        var hidden = await api.Data.CreateProblemAsync(owner, published: false);
        // The stranger's own comment, written while the problem was still visible to them.
        var ownComment = await AddCommentAsync(hidden, stranger);
        var othersComment = await AddCommentAsync(hidden, owner);
        var client = await api.Data.ClientForAsync(stranger);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Problems/{hidden}/discussion")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/Problems/{hidden}/discussion", new { body = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(Comment(ownComment), new { body = "edited" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(Comment(othersComment))).StatusCode);
        Assert.True(await ExistsAsync(othersComment));
        Assert.Equal("text", await api.WithDbAsync(db => db.ProblemComments.Where(c => c.Id == ownComment).Select(c => c.Body).SingleAsync()));
    }
}

/// <summary>OD-14: a contest always keeps exactly one group; only an upcoming contest can be moved.</summary>
[Collection(ApiCollection.Name)]
public class ContestGroupIntegrityTests(ApiFixture api)
{
    private Task<int[]> GroupsOfAsync(int contestId) => api.WithDbAsync(db =>
        db.GroupContests.Where(gc => gc.ContestId == contestId).Select(gc => gc.GroupId).ToArrayAsync());

    [Fact]
    public async Task Upcoming_contest_cannot_be_removed_from_its_group_by_trainer_or_admin()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));

        foreach (var user in new[] { trainer, await api.Data.CreateUserAsync(Role.Admin) })
        {
            var response = await (await api.Data.ClientForAsync(user)).DeleteAsync($"/Group/{contest.GroupId}/contests/{contest.ContestId}");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("CONTEST_GROUP_REQUIRED", await response.ErrorCodeAsync());
        }
        Assert.Equal([contest.GroupId], await GroupsOfAsync(contest.ContestId));

        // An unrelated trainer is refused for lack of rights, as before.
        var stranger = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.DeleteAsync($"/Group/{contest.GroupId}/contests/{contest.ContestId}")).StatusCode);
    }

    [Fact]
    public async Task Upcoming_contest_is_moved_to_another_group_in_one_step()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var member = await api.Data.CreateUserAsync(Role.Student);
        var newMember = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), students: member);
        var target = await api.Data.CreateGroupAsync(trainer, newMember);
        var client = await api.Data.ClientForAsync(trainer);

        var response = await client.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { groupId = target });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([target], await GroupsOfAsync(contest.ContestId));
        Assert.Equal(target, (await response.ReadJsonAsync()).GetProperty("groupId").GetInt32());
        // The contest itself is unchanged.
        Assert.Equal([contest.ProblemId], await api.WithDbAsync(db =>
            db.Contests.Where(c => c.Id == contest.ContestId).SelectMany(c => c.Problems.Select(p => p.ID)).ToArrayAsync()));

        // Eligibility follows the group: once it runs, the new group's member takes part, the old one does not.
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(5)))
        {
            var submit = $"/api/Problems/{contest.ProblemId}/submit";
            var body = new { solutionText = "x", contestId = contest.ContestId };
            Assert.Equal(HttpStatusCode.OK, (await (await api.Data.ClientForAsync(newMember)).PostAsJsonAsync(submit, body)).StatusCode);
            Assert.Equal("NOT_CONTEST_PARTICIPANT", await (await (await api.Data.ClientForAsync(member)).PostAsJsonAsync(submit, body)).ErrorCodeAsync());
        }
    }

    [Fact]
    public async Task Failed_move_leaves_the_contest_in_its_group()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var otherTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var foreignGroup = await api.Data.CreateGroupAsync(otherTrainer);
        var client = await api.Data.ClientForAsync(trainer);

        // Into a group of another trainer.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { groupId = foreignGroup })).StatusCode);
        // Into a group that does not exist.
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { groupId = int.MaxValue })).StatusCode);
        // By a trainer who does not manage the contest.
        var ownGroupOfOther = await api.Data.CreateGroupAsync(otherTrainer);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await api.Data.ClientForAsync(otherTrainer)).PutAsJsonAsync($"/Contest/{contest.ContestId}", new { groupId = ownGroupOfOther })).StatusCode);
        // A valid group together with an invalid change: nothing is applied.
        var ownSecondGroup = await api.Data.CreateGroupAsync(trainer);
        var now = api.Factory.Clock.UtcNow;
        var invalid = await client.PutAsJsonAsync($"/Contest/{contest.ContestId}",
            new { groupId = ownSecondGroup, startAt = now.AddHours(5), endAt = now.AddHours(4) });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        Assert.Equal([contest.GroupId], await GroupsOfAsync(contest.ContestId));

        // An admin may move it anywhere.
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { groupId = foreignGroup })).StatusCode);
        Assert.Equal([foreignGroup], await GroupsOfAsync(contest.ContestId));
    }

    [Theory]
    [InlineData(-1, 1, false, HttpStatusCode.Conflict, "CONTEST_RUNNING")]
    [InlineData(-3, -1, false, HttpStatusCode.Forbidden, "CONTEST_ENDED")]
    [InlineData(1, 2, true, HttpStatusCode.Conflict, "CONTEST_CANCELLED")]
    public async Task Started_or_cancelled_contest_cannot_be_moved_or_removed_by_anyone(
        int startsInHours, int endsInHours, bool cancel, HttpStatusCode expectedStatus, string expectedCode)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours), students: student);
        var target = await api.Data.CreateGroupAsync(trainer);
        var owner = await api.Data.ClientForAsync(trainer);
        if (cancel)
            Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{contest.ContestId}/cancel", null)).StatusCode);
        var submissionId = startsInHours < 0 ? await api.Data.AddContestSubmissionAsync(contest, student, "kept") : 0;

        foreach (var client in new[] { owner, await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin)) })
        {
            var move = await client.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { groupId = target });
            Assert.Equal(expectedStatus, move.StatusCode);
            Assert.Equal(expectedCode, await move.ErrorCodeAsync());

            var remove = await client.DeleteAsync($"/Group/{contest.GroupId}/contests/{contest.ContestId}");
            Assert.Equal(expectedStatus, remove.StatusCode);
            Assert.Equal(expectedCode, await remove.ErrorCodeAsync());

            var attach = await client.PostAsJsonAsync($"/Group/{target}/contests", new { contestId = contest.ContestId });
            Assert.Equal(expectedCode, await attach.ErrorCodeAsync());
        }

        Assert.Equal([contest.GroupId], await GroupsOfAsync(contest.ContestId));
        if (submissionId != 0)
            Assert.True(await api.WithDbAsync(db => db.ProblemStudents.AnyAsync(ps => ps.Id == submissionId)));
    }

    [Fact]
    public async Task Contest_that_already_has_a_group_cannot_be_attached_to_a_second_one()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var second = await api.Data.CreateGroupAsync(trainer);

        var response = await (await api.Data.ClientForAsync(trainer)).PostAsJsonAsync($"/Group/{second}/contests", new { contestId = contest.ContestId });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([contest.GroupId], await GroupsOfAsync(contest.ContestId));
    }

    [Fact]
    public async Task Deleting_a_group_never_leaves_a_live_contest_without_a_group()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(trainer);

        // With a running contest the group cannot be deleted at all.
        var running = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var refused = await client.DeleteAsync($"/Group/{running.GroupId}");
        Assert.Equal("CONTEST_RUNNING", await refused.ErrorCodeAsync());
        Assert.Equal([running.GroupId], await GroupsOfAsync(running.ContestId));

        // With an ended contest it cannot be deleted either (OD-46): the group, the link,
        // the contest and its results all stay as they are.
        var ended = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var submissionId = await api.Data.AddContestSubmissionAsync(ended, student, "kept", score: 5);
        Assert.Equal("GROUP_HAS_HISTORY", await (await client.DeleteAsync($"/Group/{ended.GroupId}")).ErrorCodeAsync());
        Assert.Equal([ended.GroupId], await GroupsOfAsync(ended.ContestId));
        Assert.False(await api.WithDbAsync(db => db.Contests.Where(c => c.Id == ended.ContestId).Select(c => c.IsDeleted).SingleAsync()));
        Assert.Equal(5, await api.WithDbAsync(db => db.ProblemStudents.Where(ps => ps.Id == submissionId).Select(ps => ps.Score).SingleAsync()));

        // A group with only an upcoming contest is deleted, and that contest is archived
        // with it: none stays visible without a group.
        var upcoming = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        Assert.True((await client.DeleteAsync($"/Group/{upcoming.GroupId}")).IsSuccessStatusCode);
        Assert.True(await api.WithDbAsync(db => db.Contests.Where(c => c.Id == upcoming.ContestId).Select(c => c.IsDeleted).SingleAsync()));
        Assert.Equal(0, await api.WithDbAsync(db => db.Contests.CountAsync(c => !c.IsDeleted && !db.GroupContests.Any(gc => gc.ContestId == c.Id))));
    }
}

/// <summary>OD-17, OD-38, OD-39 and atomic bulk membership: decisions confirmed for the WP-3b behaviour.</summary>
[Collection(ApiCollection.Name)]
public class ApprovedParticipationEdgeCaseTests(ApiFixture api) : ParticipationTestBase(api)
{
    private async Task<(int Count, int Leaderboard)> ParticipantsAsync(TestUser trainer, TestContest contest)
    {
        var client = await Api.Data.ClientForAsync(trainer);
        return (
            (await (await client.GetAsync($"/Contest/{contest.ContestId}")).ReadJsonAsync()).GetProperty("studentCount").GetInt32(),
            (await (await client.GetAsync($"/Contest/{contest.ContestId}/leaderboard")).ReadJsonAsync()).GetArrayLength());
    }

    [Fact]
    public async Task Withdrawing_one_of_several_submissions_keeps_the_participant_and_the_last_one_removes_them()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var secondProblem = await AddSecondProblemAsync(trainer, contest);
        var client = await Api.Data.ClientForAsync(student);
        async Task<int> SubmitAsync(int problemId) =>
            (await (await client.PostAsJsonAsync($"/api/Problems/{problemId}/submit", Solution(contest.ContestId, "x"))).ReadJsonAsync())
            .GetProperty("submissionId").GetInt32();
        var first = await SubmitAsync(contest.ProblemId);
        var second = await SubmitAsync(secondProblem);
        Assert.Equal((1, 1), await ParticipantsAsync(trainer, contest));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/Problems/submissions/{first}")).StatusCode);
        Assert.Equal((1, 1), await ParticipantsAsync(trainer, contest));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/Problems/submissions/{second}")).StatusCode);
        Assert.Equal((0, 0), await ParticipantsAsync(trainer, contest));
    }

    [Fact]
    public async Task Legacy_enrollment_without_a_submission_is_kept_but_is_not_participation()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var legacy = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        await AddLegacyEnrollmentAsync(contest.ContestId, legacy);
        var client = await Api.Data.ClientForAsync(legacy);

        Assert.Equal((0, 0), await ParticipantsAsync(trainer, contest));
        // No history, no leaderboard, no statements.
        Assert.False((await client.GetAsync($"/Contest/{contest.ContestId}/leaderboard")).IsSuccessStatusCode);
        Assert.DoesNotContain("SECRET-STATEMENT", await (await client.GetAsync($"/Contest/{contest.ContestId}/my-problems")).Content.ReadAsStringAsync());
        // The record is untouched and no membership was created from it.
        Assert.Equal(1, await Api.WithDbAsync(db => db.ContestStudents.CountAsync(cs => cs.ContestId == contest.ContestId && cs.StudentId == legacy.StudentId)));
        Assert.Equal(0, await MembershipCountAsync(contest.GroupId, legacy));
    }

    [Fact]
    public async Task After_a_trainer_change_the_current_trainer_grades_and_the_former_one_does_not_unless_they_created_the_contest()
    {
        var creator = await Api.Data.CreateUserAsync(Role.Trainer);
        var former = await Api.Data.CreateUserAsync(Role.Trainer);
        var current = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(creator, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var submissionId = await Api.Data.AddContestSubmissionAsync(contest, student, "answer", score: 10);
        var grade = $"/api/Problems/submissions/{submissionId}/grade";
        var list = $"/api/Problems/{contest.ProblemId}/submissions?contestId={contest.ContestId}";
        Task<int?> ScoreAsync() => Api.WithDbAsync(db => db.ProblemStudents.Where(x => x.Id == submissionId).Select(x => x.Score).SingleAsync());

        await SetGroupTrainerAsync(contest.GroupId, former);
        var formerClient = await Api.Data.ClientForAsync(former);
        Assert.Equal(HttpStatusCode.OK, (await formerClient.PutAsJsonAsync(grade, new { grade = 20, feedback = "by former" })).StatusCode);

        // The group gets a new trainer. The former trainer's existing token is still valid,
        // but the decision is taken from the current data on every request.
        await SetGroupTrainerAsync(contest.GroupId, current);

        var refused = await formerClient.PutAsJsonAsync(grade, new { grade = 99 });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("NOT_CONTEST_OWNER", await refused.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await formerClient.GetAsync(list)).StatusCode);
        Assert.Equal(20, await ScoreAsync());

        Assert.Equal(HttpStatusCode.OK, (await (await Api.Data.ClientForAsync(current)).PutAsJsonAsync(grade, new { grade = 30, feedback = "by current" })).StatusCode);
        Assert.Equal(30, await ScoreAsync());

        // The creator never led the group and still grades.
        Assert.Equal(HttpStatusCode.OK, (await (await Api.Data.ClientForAsync(creator)).PutAsJsonAsync(grade, new { grade = 40, feedback = "by creator" })).StatusCode);
        Assert.Equal(40, await ScoreAsync());
        Assert.Equal("by creator", await Api.WithDbAsync(db => db.ProblemStudents.Where(x => x.Id == submissionId).Select(x => x.Feedback).SingleAsync()));
    }

    [Fact]
    public async Task Bulk_add_with_one_ineligible_student_adds_nobody_and_reveals_no_personal_data()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var existing = await Api.Data.CreateUserAsync(Role.Student);
        var accepted = await Api.Data.CreateUserAsync(Role.Student);
        var pending = await Api.Data.CreateUserAsync(Role.Student, accepted: false);
        var groupId = await Api.Data.CreateGroupAsync(trainer, existing);

        var response = await (await Api.Data.ClientForAsync(trainer)).PostAsJsonAsync(
            $"/Group/{groupId}/students", new { studentIds = new[] { accepted.StudentId, pending.StudentId } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("STUDENT_NOT_ACCEPTED", await response.ErrorCodeAsync());
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(pending.Email, text);
        Assert.DoesNotContain(pending.UserName, text);
        Assert.DoesNotContain("900000001", text);
        Assert.Equal([existing.StudentId!.Value], await Api.WithDbAsync(db =>
            db.GroupStudents.Where(gs => gs.GroupId == groupId).Select(gs => gs.StudentId).ToArrayAsync()));
    }
}
