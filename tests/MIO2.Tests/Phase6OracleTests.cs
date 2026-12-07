using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace MIO2.Tests;

/// <summary>
/// Phase 6 (§37): seeded random histories written through the API, then every stored
/// counter and every returned statistic compared with the independent oracle. The seeds are
/// fixed and printed, so any failure can be replayed exactly.
/// </summary>
public class Phase6OracleTests(CliHost host, ITestOutputHelper output) : IClassFixture<CliHost>
{
    private PmoApiFactory F => host.Factory;
    private TestData Data => host.Data;

    public static TheoryData<int> Seeds => new() { 11, 2026, 4242, 90001, 777331 };

    private sealed class Contest
    {
        public required TestContest Info;
        public List<int> Problems = [];
        public List<TestUser> Members = [];
        public string State = "running";   // running, ended, cancelled, archived
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Random_history_matches_the_oracle(int seed)
    {
        output.WriteLine($"seed {seed}");
        var random = new Random(seed);
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);

        var students = new List<TestUser>();
        for (var i = 0; i < 6; i++) students.Add(await Data.CreateUserAsync(Role.Student));
        var clients = new Dictionary<int, HttpClient>();
        foreach (var s in students) clients[s.StudentId!.Value] = await Data.ClientForAsync(s);

        var bankProblems = new List<int>();
        for (var i = 0; i < 5; i++) bankProblems.Add(await Data.CreateProblemAsync(trainerUser));
        var bankRows = new List<(int Id, int Student, bool Published)>();
        var contests = new List<Contest>();
        var submissions = new List<(int Id, Contest Contest, int Student)>();
        var ops = new Dictionary<string, int>();

        async Task Expect(HttpResponseMessage response, string op, params HttpStatusCode[] allowed)
        {
            ops[op] = ops.GetValueOrDefault(op) + 1;
            Assert.True(allowed.Contains(response.StatusCode),
                $"seed {seed}, {op}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        for (var step = 0; step < 90; step++)
        {
            var student = students[random.Next(students.Count)];
            var sid = student.StudentId!.Value;
            var client = clients[sid];
            switch (random.Next(10))
            {
                case 0 or 1:   // bank solution, sometimes a draft
                {
                    var problem = bankProblems[random.Next(bankProblems.Count)];
                    var draft = random.Next(3) == 0;
                    var r = await client.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = $"s{step}", saveAsDraft = draft });
                    // Refused while the problem is in one of the student's running contests.
                    await Expect(r, "bank-submit", HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
                    if (r.StatusCode == HttpStatusCode.OK)
                        bankRows.Add(((await r.ReadJsonAsync()).GetProperty("id").GetInt32(), sid, !draft));
                    break;
                }
                case 2:   // publish / hide / delete a bank solution
                {
                    var mine = bankRows.Where(b => b.Student == sid).ToList();
                    if (mine.Count == 0) break;
                    var row = mine[random.Next(mine.Count)];
                    if (random.Next(3) == 0)
                    {
                        var r = await client.DeleteAsync($"/api/Problems/bank-submissions/{row.Id}");
                        await Expect(r, "bank-delete", HttpStatusCode.NoContent, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
                        if (r.StatusCode == HttpStatusCode.NoContent) bankRows.Remove(row);
                    }
                    else
                    {
                        var r = await client.PatchAsJsonAsync($"/api/Problems/bank-submissions/{row.Id}/visibility", new { isPublished = !row.Published });
                        await Expect(r, "bank-visibility", HttpStatusCode.NoContent, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
                        if (r.StatusCode == HttpStatusCode.NoContent) bankRows[bankRows.IndexOf(row)] = row with { Published = !row.Published };
                    }
                    break;
                }
                case 3 when contests.Count(c => c.State == "running") < 3:   // a new running contest
                {
                    var members = students.Where(_ => random.Next(2) == 0).DefaultIfEmpty(student).ToArray();
                    // Sometimes it reuses a bank problem (same problem in bank and contest).
                    int? reuse = random.Next(3) == 0 ? bankProblems[random.Next(bankProblems.Count)] : null;
                    var info = await Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, reuse, members);
                    var contest = new Contest { Info = info, Problems = [info.ProblemId], Members = [.. members] };
                    if (random.Next(2) == 0)
                    {
                        var extra = await Data.CreateProblemAsync(trainerUser, bankProblem: false);
                        await P6.AddProblemsAsync(F, info.ContestId, extra);
                        contest.Problems.Add(extra);
                    }
                    contests.Add(contest);
                    break;
                }
                case 4 or 5:   // contest submission
                {
                    var open = contests.Where(c => c.State == "running" && c.Members.Any(m => m.StudentId == sid)).ToList();
                    if (open.Count == 0) break;
                    var contest = open[random.Next(open.Count)];
                    var problem = contest.Problems[random.Next(contest.Problems.Count)];
                    var r = await client.PostAsJsonAsync($"/api/Problems/{problem}/submit", new { solutionText = $"c{step}", contestId = contest.Info.ContestId });
                    await Expect(r, "submit", HttpStatusCode.OK, HttpStatusCode.Conflict);
                    if (r.StatusCode == HttpStatusCode.OK)
                        submissions.Add(((await r.ReadJsonAsync()).GetProperty("submissionId").GetInt32(), contest, sid));
                    break;
                }
                case 6:   // withdrawal
                {
                    // Only current members may withdraw (a removed member keeps the history only).
                    var mine = submissions.Where(s => s.Student == sid && s.Contest.State == "running" &&
                                                      s.Contest.Members.Any(m => m.StudentId == sid)).ToList();
                    if (mine.Count == 0) break;
                    var s = mine[random.Next(mine.Count)];
                    await Expect(await client.DeleteAsync($"/api/Problems/submissions/{s.Id}"), "withdraw", HttpStatusCode.NoContent);
                    submissions.Remove(s);
                    break;
                }
                case 7:   // end, cancel or archive a contest
                {
                    if (contests.Count == 0) break;
                    var contest = contests[random.Next(contests.Count)];
                    if (contest.State == "running" && random.Next(3) == 0)
                    {
                        await Expect(await trainer.PostAsync($"/Contest/{contest.Info.ContestId}/cancel", null), "cancel", HttpStatusCode.OK);
                        contest.State = "cancelled";
                    }
                    else if (contest.State == "running")
                    {
                        await P6.EndAsync(F, contest.Info.ContestId);
                        contest.State = "ended";
                    }
                    else if (contest.State is "ended" or "cancelled" && random.Next(2) == 0)
                    {
                        var r = await trainer.DeleteAsync($"/Contest/{contest.Info.ContestId}");
                        await Expect(r, "archive", HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.Conflict, HttpStatusCode.Forbidden);
                        if (r.IsSuccessStatusCode) contest.State = "archived";
                    }
                    break;
                }
                case 8:   // grading
                {
                    var gradable = submissions.Where(s => s.Contest.State == "ended").ToList();
                    if (gradable.Count == 0) break;
                    var s = gradable[random.Next(gradable.Count)];
                    var grade = random.Next(4) == 0 ? 0 : random.Next(1, 101);
                    await Expect(await trainer.PutAsJsonAsync($"/api/Problems/submissions/{s.Id}/grade", new { grade, feedback = "f" }), "grade", HttpStatusCode.OK);
                    break;
                }
                case 9:   // remove a student from a contest's group (results stay)
                {
                    var contest = contests.Where(c => c.Members.Count > 1).OrderBy(_ => random.Next()).FirstOrDefault();
                    if (contest == null) break;
                    var member = contest.Members[random.Next(contest.Members.Count)];
                    var r = await trainer.DeleteAsync($"/Group/{contest.Info.GroupId}/students/{member.StudentId}");
                    await Expect(r, "remove-member", HttpStatusCode.OK, HttpStatusCode.NoContent);
                    contest.Members.Remove(member);
                    break;
                }
            }
        }
        output.WriteLine("operations: " + string.Join(", ", ops.OrderBy(o => o.Key).Select(o => $"{o.Key}={o.Value}")));

        // End every running contest so no problem is bank-restricted when the lists are compared.
        foreach (var c in contests.Where(c => c.State == "running")) { await P6.EndAsync(F, c.Info.ContestId); c.State = "ended"; }

        var oracle = await P6.OracleAsync(F);
        oracle.AssertAllStoredCounters($"seed {seed}");

        var batch = (await (await admin.PostAsJsonAsync("/Student/batch", new { ids = students.Select(s => s.StudentId).ToArray() })).ReadJsonAsync()).GetProperty("students");
        foreach (var s in students)
        {
            var sid = s.StudentId!.Value;
            foreach (var view in new[] { await P6.GetJsonAsync(admin, $"/Student/{sid}"), await P6.GetJsonAsync(clients[sid], "/Student/me"),
                                         batch.EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == sid) })
            {
                Assert.True(oracle.BankSolved(sid) == view.GetProperty("bankSolved").GetInt32(), $"seed {seed} student {sid} bankSolved");
                Assert.True(oracle.ContestSolved(sid) == view.GetProperty("contestSolved").GetInt32(), $"seed {seed} student {sid} contestSolved");
                Assert.True(oracle.TotalSolved(sid) == view.GetProperty("totalSolved").GetInt32(), $"seed {seed} student {sid} totalSolved");
                Assert.True(oracle.TotalPoints(sid) == view.GetProperty("totalPoints").GetInt32(), $"seed {seed} student {sid} totalPoints");
                Assert.True(oracle.Rank(sid) == P6.IntOrNull(view, "rank"), $"seed {seed} student {sid} rank");
            }
            var basic = (await P6.GetJsonAsync(admin, $"/User/{s.UserId}")).GetProperty("basicStudent");
            Assert.Equal(oracle.TotalSolved(sid), basic.GetProperty("totalSolved").GetInt32());
            Assert.Equal(oracle.TotalPoints(sid), basic.GetProperty("totalPoints").GetInt32());

            var expected = oracle.BankSet(sid).Union(oracle.ContestSet(sid)).Order().ToList();
            var listed = (await P6.GetJsonAsync(clients[sid], "/api/Problems/my-solutions")).EnumerateArray()
                .Select(x => x.GetProperty("problemId").GetInt32()).Distinct().Order().ToList();
            Assert.True(expected.SequenceEqual(listed), $"seed {seed} student {sid} my-solutions: expected [{string.Join(",", expected)}] got [{string.Join(",", listed)}]");
        }

        // Group statistics and contest results.
        foreach (var c in contests)
        {
            var members = await P6.GetJsonAsync(admin, $"/Group/{c.Info.GroupId}/students");
            foreach (var m in members.EnumerateArray())
            {
                var sid = m.GetProperty("studentId").GetInt32();
                Assert.True(oracle.GroupSolved(c.Info.GroupId, sid) == m.GetProperty("problemSolved").GetInt32(), $"seed {seed} group {c.Info.GroupId} student {sid}");
            }
            if (c.State == "archived") continue;
            var board = await P6.GetJsonAsync(admin, $"/Contest/{c.Info.ContestId}/leaderboard");
            var expectedScores = oracle.Submissions.Where(x => x.ContestId == c.Info.ContestId).GroupBy(x => x.StudentId)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Score ?? 0));
            Assert.Equal(expectedScores.Count, board.GetArrayLength());
            foreach (var row in board.EnumerateArray())
            {
                Assert.Equal(expectedScores[row.GetProperty("studentId").GetInt32()], row.GetProperty("score").GetInt32());
                Assert.Equal(c.State == "cancelled", row.GetProperty("contestCancelled").GetBoolean());
            }
        }
    }
}
