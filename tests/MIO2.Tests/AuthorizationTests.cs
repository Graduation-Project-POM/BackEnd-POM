using System.Net;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>Role and ownership checks as they behave today.</summary>
[Collection(ApiCollection.Name)]
public class AuthorizationTests(ApiFixture api)
{
    [Theory]
    [InlineData("/User")]
    [InlineData("/User/me")]
    [InlineData("/User/approvals")]
    [InlineData("/Student")]
    [InlineData("/Student/me")]
    [InlineData("/Student/1")]
    [InlineData("/Trainer")]
    [InlineData("/Trainer/1")]
    [InlineData("/Group")]
    [InlineData("/Group/my")]
    [InlineData("/Group/1")]
    [InlineData("/Contest")]
    [InlineData("/Contest/1")]
    [InlineData("/Contest/1/leaderboard")]
    [InlineData("/api/Problems")]
    [InlineData("/api/Problems/1")]
    [InlineData("/api/Problems/1/all-solutions")]
    [InlineData("/api/Problems/1/discussion")]
    public async Task Anonymous_requests_to_protected_routes_are_unauthorized(string route)
    {
        var response = await api.Data.AnonymousClient().GetAsync(route);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/User")]
    [InlineData("/User/approvals")]
    [InlineData("/User/1")]
    [InlineData("/Student")]
    [InlineData("/Student/accepted")]
    [InlineData("/Trainer")]
    [InlineData("/Trainer/me")]
    [InlineData("/Group")]
    [InlineData("/Group/1")]
    [InlineData("/Contest")]
    [InlineData("/Contest/1")]
    [InlineData("/api/Problems/1/submissions")]
    public async Task Student_is_forbidden_on_staff_routes(string route)
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
    }

    [Theory]
    [InlineData("/User")]
    [InlineData("/User/approvals")]
    [InlineData("/User/1")]
    [InlineData("/Student")]
    [InlineData("/Student/me")]
    [InlineData("/Trainer")]
    [InlineData("/Group/my")]
    [InlineData("/Contest/1/my-problems")]
    [InlineData("/api/Problems/my-solutions")]
    public async Task Trainer_is_forbidden_on_admin_and_student_routes(string route)
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
    }

    [Theory]
    [InlineData("/User")]
    [InlineData("/User/approvals")]
    [InlineData("/User/me")]
    [InlineData("/Student")]
    [InlineData("/Student/accepted")]
    [InlineData("/Trainer")]
    [InlineData("/Group")]
    [InlineData("/Contest")]
    [InlineData("/api/Problems")]
    public async Task Admin_can_read_management_lists(string route)
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(route)).StatusCode);
    }

    [Theory]
    [InlineData("/Student/me")]
    [InlineData("/Trainer/me")]
    [InlineData("/Group/my")]
    public async Task Admin_is_forbidden_on_role_specific_self_routes(string route)
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
    }

    [Fact]
    public async Task Trainer_sees_only_their_own_groups()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var other = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(owner);

        var ownerClient = await api.Data.ClientForAsync(owner);
        var otherClient = await api.Data.ClientForAsync(other);

        Assert.Equal(HttpStatusCode.OK, (await ownerClient.GetAsync($"/Group/{groupId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await otherClient.GetAsync($"/Group/{groupId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await otherClient.DeleteAsync($"/Group/{groupId}")).StatusCode);

        var othersList = await (await otherClient.GetAsync("/Group")).ReadJsonAsync();
        Assert.DoesNotContain(othersList.EnumerateArray(), g => g.GetProperty("id").GetInt32() == groupId);
    }

    [Fact]
    public async Task Group_roster_is_visible_to_members_only()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var member = await api.Data.CreateUserAsync(Role.Student);
        var outsider = await api.Data.CreateUserAsync(Role.Student);
        var groupId = await api.Data.CreateGroupAsync(trainer, member);

        Assert.Equal(HttpStatusCode.OK,
            (await (await api.Data.ClientForAsync(member)).GetAsync($"/Group/{groupId}/students")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await api.Data.ClientForAsync(outsider)).GetAsync($"/Group/{groupId}/students")).StatusCode);
    }

    [Fact]
    public async Task Trainer_cannot_manage_another_trainers_contest()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var other = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(owner, TimeSpan.FromHours(1), TimeSpan.FromHours(2));

        var otherClient = await api.Data.ClientForAsync(other);

        Assert.Equal(HttpStatusCode.Forbidden, (await otherClient.GetAsync($"/Contest/{contest.ContestId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await otherClient.DeleteAsync($"/Contest/{contest.ContestId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await (await api.Data.ClientForAsync(owner)).GetAsync($"/Contest/{contest.ContestId}")).StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_delete_their_own_account()
    {
        var admin = await api.Data.CreateUserAsync(Role.Admin);
        var client = await api.Data.ClientForAsync(admin);

        var response = await client.DeleteAsync($"/User/{admin.UserId}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("CANNOT_DELETE_SELF", await response.ErrorCodeAsync());
    }
}
