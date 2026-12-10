using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

[Collection(ApiCollection.Name)]
public class UnlimitedBankSubmissionsTests(ApiFixture api)
{
    [Fact]
    public async Task Student_can_submit_after_more_than_one_hundred_existing_submissions()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        for (var i = 0; i < 101; i++)
            await api.Data.AddBankSubmissionAsync(problemId, student, $"existing-{i}", published: false);

        var client = await api.Data.ClientForAsync(student);
        var response = await client.PostAsJsonAsync(
            $"/api/Problems/{problemId}/bank-submit",
            new { solutionText = "another submission" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(102, await api.WithDbAsync(db =>
            db.ProblemBankSubmissions.CountAsync(s => s.ProblemId == problemId && s.StudentId == student.StudentId)));
    }

    [Fact]
    public async Task Removed_settings_and_submission_limit_routes_are_not_available()
    {
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(null);
        var client = await api.Data.ClientForAsync(student);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/Settings")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/Problems/{problemId}/bank/submission-limit")).StatusCode);
    }
}
