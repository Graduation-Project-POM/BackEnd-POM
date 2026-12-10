using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// OD-42: only accepted and active students can join a group. Deactivated students are refused
/// until reactivated; their existing memberships and history stay. Bulk requests are all-or-nothing.
/// </summary>
[Collection(ApiCollection.Name)]
public class DeactivatedStudentGroupTests(ApiFixture api) : ParticipationTestBase(api)
{
    private const int Repetitions = 10;

    private async Task<HttpResponseMessage> SetActiveAsync(HttpClient admin, TestUser user, bool active)
    {
        var row = await Api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        return await admin.PutAsJsonAsync($"/User/{user.UserId}", new Dictionary<string, object?>
        {
            ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName,
            ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = row.ProfileImageUrl, ["isActive"] = active,
        });
    }

    private static Task<HttpResponseMessage> AddAsync(HttpClient client, int groupId, params TestUser[] students) =>
        client.PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = students.Select(s => s.StudentId).ToArray() });

    private async Task<HttpClient> AdminAsync() => await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Admin));

    [Theory]
    [InlineData(Role.Trainer)]
    [InlineData(Role.Admin)]
    public async Task Deactivated_student_is_refused_alone_or_in_a_batch_and_nobody_is_added(Role role)
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var caller = role == Role.Trainer ? trainer : await Api.Data.CreateUserAsync(Role.Admin);
        var existing = await Api.Data.CreateUserAsync(Role.Student);
        var accepted = await Api.Data.CreateUserAsync(Role.Student);
        var inactive = await Api.Data.CreateUserAsync(Role.Student, active: false);
        var groupId = await Api.Data.CreateGroupAsync(trainer, existing);
        var client = await Api.Data.ClientForAsync(caller);

        foreach (var response in new[] { await AddAsync(client, groupId, inactive), await AddAsync(client, groupId, accepted, inactive) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("STUDENT_DEACTIVATED", await response.ErrorCodeAsync());
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains(inactive.StudentId.ToString()!, body);
            Assert.DoesNotContain(inactive.Email, body);                       // ids only, no personal data
            Assert.DoesNotContain(inactive.UserName, body);
        }
        Assert.Equal(0, await MembershipCountAsync(groupId, inactive));
        Assert.Equal(0, await MembershipCountAsync(groupId, accepted));      // all-or-nothing
        Assert.Equal(1, await MembershipCountAsync(groupId, existing));
    }

    [Fact]
    public async Task Pending_and_deactivated_students_are_refused_and_pending_is_reported_first()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var both = await Api.Data.CreateUserAsync(Role.Student, accepted: false, active: false);
        var groupId = await Api.Data.CreateGroupAsync(trainer);

        var response = await AddAsync(await Api.Data.ClientForAsync(trainer), groupId, both);

        Assert.Equal("STUDENT_NOT_ACCEPTED", await response.ErrorCodeAsync());
        Assert.Equal(0, await MembershipCountAsync(groupId, both));
    }

    [Fact]
    public async Task Deactivation_keeps_existing_memberships_and_reactivation_allows_new_ones()
    {
        var admin = await AdminAsync();
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var oldGroup = await Api.Data.CreateGroupAsync(trainer, student);
        var newGroup = await Api.Data.CreateGroupAsync(trainer);
        var client = await Api.Data.ClientForAsync(trainer);

        Assert.Equal(HttpStatusCode.OK, (await SetActiveAsync(admin, student, false)).StatusCode);
        Assert.Equal(1, await MembershipCountAsync(oldGroup, student));     // history preserved
        Assert.Equal("STUDENT_DEACTIVATED", await (await AddAsync(client, newGroup, student)).ErrorCodeAsync());

        Assert.Equal(HttpStatusCode.OK, (await SetActiveAsync(admin, student, true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AddAsync(client, newGroup, student)).StatusCode);
        Assert.Equal(1, await MembershipCountAsync(newGroup, student));
        Assert.Equal(1, await MembershipCountAsync(oldGroup, student));
    }

    [Fact]
    public async Task A_rejected_registration_no_longer_exists_and_is_reported_missing_not_added()
    {
        // Rejecting a registration deletes the pending account, so there is no "rejected" student to add.
        var admin = await AdminAsync();
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var rejected = await Api.Data.CreateUserAsync(Role.Student, accepted: false);
        var groupId = await Api.Data.CreateGroupAsync(trainer);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/User/{rejected.UserId}")).StatusCode);

        var response = await AddAsync(await Api.Data.ClientForAsync(trainer), groupId, rejected);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadJsonAsync();
        Assert.Contains(rejected.StudentId!.Value, body.GetProperty("missingIds").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(0, await MembershipCountAsync(groupId, rejected));
    }

    [Fact]
    public async Task Adding_and_deactivating_at_the_same_time_never_fails_and_never_adds_after_deactivation()
    {
        var admin = await AdminAsync();
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var client = await Api.Data.ClientForAsync(trainer);
        int added = 0, refused = 0;
        for (var i = 0; i < Repetitions; i++)
        {
            var student = await Api.Data.CreateUserAsync(Role.Student);
            var other = await Api.Data.CreateUserAsync(Role.Student);
            var groupId = await Api.Data.CreateGroupAsync(trainer);

            var add = AddAsync(client, groupId, other, student);
            var deactivate = SetActiveAsync(admin, student, false);
            await Task.WhenAll(add, deactivate);

            Assert.Equal(HttpStatusCode.OK, (await deactivate).StatusCode);
            var members = await MembershipCountAsync(groupId, student) + await MembershipCountAsync(groupId, other);
            if ((await add).StatusCode == HttpStatusCode.OK) { added++; Assert.Equal(2, members); }   // the add finished first
            else
            {
                refused++;
                Assert.Equal(HttpStatusCode.BadRequest, (await add).StatusCode);
                Assert.Equal("STUDENT_DEACTIVATED", await (await add).ErrorCodeAsync());
                Assert.Equal(0, members);                                          // all-or-nothing
            }
        }
        Assert.Equal(Repetitions, added + refused);
    }

    [Fact]
    public async Task Adding_and_reactivating_at_the_same_time_never_fails()
    {
        var admin = await AdminAsync();
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var client = await Api.Data.ClientForAsync(trainer);
        for (var i = 0; i < Repetitions; i++)
        {
            var student = await Api.Data.CreateUserAsync(Role.Student, active: false);
            var groupId = await Api.Data.CreateGroupAsync(trainer);

            var add = AddAsync(client, groupId, student);
            var reactivate = SetActiveAsync(admin, student, true);
            await Task.WhenAll(add, reactivate);

            Assert.Equal(HttpStatusCode.OK, (await reactivate).StatusCode);
            Assert.Contains((await add).StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest });
            Assert.Equal((await add).StatusCode == HttpStatusCode.OK ? 1 : 0, await MembershipCountAsync(groupId, student));
            // Afterwards the student is active and can always be added.
            Assert.Equal(HttpStatusCode.OK, (await AddAsync(client, groupId, student)).StatusCode);
            Assert.Equal(1, await MembershipCountAsync(groupId, student));
        }
    }

    [Fact]
    public async Task Adding_and_deleting_the_account_at_the_same_time_never_fails_or_deadlocks()
    {
        var admin = await AdminAsync();
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var client = await Api.Data.ClientForAsync(trainer);
        for (var i = 0; i < Repetitions; i++)
        {
            var student = await Api.Data.CreateUserAsync(Role.Student);
            var groupId = await Api.Data.CreateGroupAsync(trainer);

            var add = AddAsync(client, groupId, student);
            var delete = admin.DeleteAsync($"/User/{student.UserId}");
            await Task.WhenAll(add, delete);

            Assert.Equal(HttpStatusCode.OK, (await add).StatusCode);                 // added, or reported missing
            var deleted = (await delete).StatusCode == HttpStatusCode.OK;
            if (!deleted) Assert.Equal(HttpStatusCode.Conflict, (await delete).StatusCode);   // the membership is protected history (OD-15)
            Assert.Equal(deleted ? 0 : 1, await MembershipCountAsync(groupId, student));
            Assert.Equal(deleted, !await Api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == student.UserId)));
        }
    }
}
