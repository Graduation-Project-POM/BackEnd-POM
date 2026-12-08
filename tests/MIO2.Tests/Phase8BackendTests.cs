using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MIO.API.Extensions;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Phase 8 backend additions needed by the frontend integration: readable Retry-After,
/// contest state in group contest lists, and local-only e-mail pickup for testing links.
/// </summary>
[Collection(ApiCollection.Name)]
public class Phase8IntegrationSupportTests(ApiFixture api)
{
    [Fact]
    public async Task Cross_origin_responses_expose_Retry_After_to_the_frontend()
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/User/me");
        request.Headers.Add("Origin", "http://localhost:5173");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Expose-Headers", out var exposed));
        Assert.Contains("Retry-After", string.Join(",", exposed!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Group_contest_lists_carry_the_contest_state_and_the_cancellation_time()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var running = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var owner = await api.Data.ClientForAsync(trainer);
        var member = await api.Data.ClientForAsync(student);

        static System.Text.Json.JsonElement Row(System.Text.Json.JsonElement list, int contestId) =>
            list.EnumerateArray().Single(c => c.GetProperty("contestId").GetInt32() == contestId);

        var before = Row(await (await member.GetAsync($"/Group/student/{student.StudentId}/contests")).ReadJsonAsync(), running.ContestId);
        Assert.Equal((int)ContestStatus.Running, before.GetProperty("status").GetInt32());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, before.GetProperty("cancelledAt").ValueKind);

        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{running.ContestId}/cancel", null)).StatusCode);

        // Both lists (the student's and the group's) show the cancellation.
        foreach (var (client, path) in new[]
                 {
                     (member, $"/Group/student/{student.StudentId}/contests"),
                     (owner, $"/Group/{running.GroupId}/contests"),
                 })
        {
            var row = Row(await (await client.GetAsync(path)).ReadJsonAsync(), running.ContestId);
            Assert.Equal((int)ContestStatus.Cancelled, row.GetProperty("status").GetInt32());
            Assert.NotEqual(System.Text.Json.JsonValueKind.Null, row.GetProperty("cancelledAt").ValueKind);
        }

        // Upcoming and ended contests get their derived state.
        var upcoming = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(2), TimeSpan.FromHours(3), students: student);
        var ended = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var list = await (await member.GetAsync($"/Group/student/{student.StudentId}/contests")).ReadJsonAsync();
        Assert.Equal((int)ContestStatus.Upcoming, Row(list, upcoming.ContestId).GetProperty("status").GetInt32());
        Assert.Equal((int)ContestStatus.Ended, Row(list, ended.ContestId).GetProperty("status").GetInt32());
    }
}

public class EmailPickupTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static IConfiguration Config(string? pickup) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:DefaultConnection"] = @"Server=(localdb)\MSSQLLocalDB;Database=Any;Trusted_Connection=True",
        ["Jwt:Issuer"] = "issuer",
        ["Jwt:Audience"] = "audience",
        ["Jwt:lifetime"] = "15",
        ["Jwt:signingkey"] = new string('k', 32),
        ["Email:PickupDirectory"] = pickup,
    }).Build();

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void Pickup_folder_is_allowed_in_local_environments(string environment) =>
        StartupConfigurationValidator.Validate(Config(Path.GetTempPath()), new Env(environment));

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Pickup_folder_stops_startup_outside_local_environments(string environment)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            StartupConfigurationValidator.Validate(Config(Path.GetTempPath()), new Env(environment)));
        Assert.Contains("Email:PickupDirectory", error.Message);
    }

    [Fact]
    public void Without_a_pickup_folder_the_rule_adds_nothing_in_production()
    {
        // Production needs further settings (e.g. Frontend:BaseUrl); only this rule is checked here.
        var error = Record.Exception(() => StartupConfigurationValidator.Validate(Config(null), new Env("Production")));
        Assert.DoesNotContain("Email:PickupDirectory", error?.Message ?? "");
    }

    [Fact]
    public async Task Pickup_folder_receives_the_message_and_nothing_is_sent()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pmo-pickup-" + Guid.NewGuid().ToString("N"));
        try
        {
            // No SMTP host: if the service tried to send, it would fail and return false.
            var service = new EmailService(NullLogger<EmailService>.Instance, new EmailSettings
            {
                SenderEmail = "noreply@example.test",
                SenderName = "PMO",
                PickupDirectory = folder,
            });

            Assert.True(await service.SendEmailAsync("someone@example.test", "Confirm your address", "<a href=\"https://app.example.test/verify-email?token=abc\">confirm</a>"));

            var file = Assert.Single(Directory.GetFiles(folder, "*.eml"));
            var message = await MimeKit.MimeMessage.LoadAsync(file);
            Assert.Equal("Confirm your address", message.Subject);
            Assert.Equal("someone@example.test", message.To.Mailboxes.Single().Address);
            Assert.Contains("/verify-email?token=abc", message.HtmlBody);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
