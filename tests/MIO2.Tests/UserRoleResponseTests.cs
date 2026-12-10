using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// The admin Users page shows each account's role from GET /User (and the Edit dialog from
/// GET /User/{id}). Both carry the current role as roleID (1 Admin, 2 Trainer, 3 Student); before,
/// neither did and every account was shown as a student.
/// </summary>
[Collection(ApiCollection.Name)]
public class UserRoleResponseTests(ApiFixture api)
{
    private async Task<HttpClient> AdminAsync() => await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

    [Fact]
    public async Task The_user_list_and_the_user_details_carry_each_accounts_current_role()
    {
        var admin = await AdminAsync();
        var otherAdmin = await api.Data.CreateUserAsync(Role.Admin);
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        // A trainer who became a student keeps the old trainer profile: the role must come from
        // the account, not from which profile exists.
        var formerTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == formerTrainer.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.RoleID, Role.Student)));

        var expected = new Dictionary<int, Role>
        {
            [otherAdmin.UserId] = Role.Admin,
            [trainer.UserId] = Role.Trainer,
            [student.UserId] = Role.Student,
            [formerTrainer.UserId] = Role.Student,
        };

        var list = await admin.GetFromJsonAsync<JsonElement>("/User");
        foreach (var (userId, role) in expected)
        {
            var row = list.EnumerateArray().Single(u => u.GetProperty("id").GetInt32() == userId);
            Assert.Equal((int)role, row.GetProperty("roleID").GetInt32());

            var details = await admin.GetFromJsonAsync<JsonElement>($"/User/{userId}");
            Assert.Equal((int)role, details.GetProperty("roleID").GetInt32());
        }
    }
}
