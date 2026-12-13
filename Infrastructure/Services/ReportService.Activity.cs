using Microsoft.EntityFrameworkCore;
using MIO.Core.DTOs.ReportDTOs;
using MIO.Core.Enums;

namespace MIO.Infrastructure.Services;

public sealed partial class ReportService
{
    // ================================================================== submissions and grading

    private sealed record WorkloadRow(int ContestId, string Title, string? Trainer, string Status, int Pending, DateTime Oldest);

    private async Task<(string, List<KpiDto>, List<ChartDto>, TableDto?)> SubmissionsAsync(ReportScope sc, Paging p, CancellationToken ct)
    {
        var view = sc.F.View is "activity" ? "activity" : "workload";
        var contestAll = sc.ContestSubs();
        var bankAll = sc.BankSubs();

        // Points come from an explicit join: reaching through the navigation inside an aggregate makes EF emit a correlated subquery.
        var contestPts = from ps in contestAll
                         join pr in db.Problems.AsNoTracking() on ps.ProblemId equals pr.ID
                         select new { ps.IsPublished, ps.Score, pr.Points };
        var c = await contestPts.GroupBy(_ => 1).Select(g => new
        {
            Published = g.Count(x => x.IsPublished),
            Drafts = g.Count(x => !x.IsPublished),
            Graded = g.Count(x => x.IsPublished && x.Score != null),
            Earned = g.Sum(x => x.IsPublished && x.Score != null ? (long)x.Score.Value : 0L),
            Max = g.Sum(x => x.IsPublished && x.Score != null ? (long)x.Points : 0L),
        }).FirstOrDefaultAsync(ct);

        // Arithmetic mean of each graded submission's own percentage (differs from the points-weighted figure).
        var percents = await contestPts.Where(x => x.IsPublished && x.Score != null && x.Points > 0)
            .Select(x => (double?)(100.0 * x.Score!.Value / x.Points)).AverageAsync(ct);

        var b = await bankAll.GroupBy(_ => 1).Select(g => new { Published = g.Count(x => x.IsPublished), Drafts = g.Count(x => !x.IsPublished) })
            .FirstOrDefaultAsync(ct);

        var contestPub = c?.Published ?? 0;
        var graded = c?.Graded ?? 0;
        var pending = contestPub - graded;
        var bankPub = b?.Published ?? 0;

        var kpis = new List<KpiDto>
        {
            K("totalSubmissions", contestPub + bankPub, "period"),
            K("bankSubmissions", bankPub, "period"),
            K("contestSubmissions", contestPub, "period"),
            K("bankDrafts", b?.Drafts ?? 0, "period"),
            K("contestDrafts", c?.Drafts ?? 0, "period"),
            K("gradedSubmissions", graded, "period"),
            K("pendingGrading", pending, "period"),
            Pct("gradingCompletionRate", Rate(graded, contestPub)),
            Pct("avgGradeWeighted", Weighted(c?.Earned ?? 0, c?.Max ?? 0)),
            Pct("avgGradeMean", percents == null ? null : Math.Round((decimal)percents.Value, 1, MidpointRounding.AwayFromZero)),
        };

        var published = contestAll.Where(x => x.IsPublished);
        var bankPublished = bankAll.Where(x => x.IsPublished);
        var contestDays = await DaysAsync(published.Select(x => x.SubmittedAt), ct);
        var bankDays = await DaysAsync(bankPublished.Select(x => x.SubmittedAt), ct);
        var gradedDays = await DaysAsync(sc.ContestSubs(PeriodOn.Graded).Where(x => x.IsPublished).Select(x => x.GradedAt!.Value), ct);

        var charts = new List<ChartDto>
        {
            Cat("sourceSplit", "donut", [("bank", bankPub), ("contest", contestPub)]),
            Cat("gradingStatus", "donut", [("graded", graded), ("pending", pending)]),
            Trend(sc, "submissionsTrend", ("contest", contestDays), ("bank", bankDays)),
            Trend(sc, "gradingTrend", ("graded", gradedDays)),
        };

        TableDto table;
        if (view == "activity")
        {
            var days = contestDays.Select(d => d.Day).Concat(bankDays.Select(d => d.Day)).Concat(gradedDays.Select(d => d.Day))
                .Distinct().OrderByDescending(d => d).ToList();
            var cd = contestDays.ToDictionary(d => d.Day, d => d.N);
            var bd = bankDays.ToDictionary(d => d.Day, d => d.N);
            var gd = gradedDays.ToDictionary(d => d.Day, d => d.N);
            table = PageRows(["date", "bankSubmissions", "contestSubmissions", "gradedOnDay"],
                days.Select(d => new List<object?> { d.ToString("yyyy-MM-dd"), bd.GetValueOrDefault(d), cd.GetValueOrDefault(d), gd.GetValueOrDefault(d) }).ToList(), p);
        }
        else
        {
            // Pending workload per contest (published contest submissions without a score).
            var pend = (await contestAll.Where(x => x.IsPublished && x.Score == null).GroupBy(x => x.ContestId)
                .Select(g => new { Id = g.Key, N = g.Count(), Oldest = g.Min(x => x.SubmittedAt) }).ToListAsync(ct)).ToList();
            var ids = pend.Select(x => x.Id).ToList();
            var contests = (await ContestsLiteAsync(db.Contests.AsNoTracking().Where(x => ids.Contains(x.Id)), ct)).ToDictionary(x => x.Id);
            var trainers = await TrainerNamesAsync(contests.Values.Where(x => x.TrainerId != null).Select(x => x.TrainerId!.Value), ct);
            var rows = pend.Select(x =>
            {
                var ct2 = contests[x.Id];
                return new WorkloadRow(x.Id, ct2.Title, ct2.TrainerId != null ? trainers.GetValueOrDefault(ct2.TrainerId.Value) : null,
                    StatusOf(ct2, sc.Now), x.N, x.Oldest);
            }).ToList();
            var keys = new Dictionary<string, Func<WorkloadRow, object?>>
            {
                ["title"] = r => r.Title, ["pending"] = r => r.Pending, ["oldest"] = r => r.Oldest, ["status"] = r => r.Status,
            };
            table = PageRows(["id", "title", "trainer", "status", "pending", "oldestPendingAt", "oldestPendingDays"],
                Ordered(rows, sc, "pending", true, keys, r => r.ContestId).Select(r => new List<object?>
                {
                    r.ContestId, r.Title, r.Trainer, r.Status, r.Pending, r.Oldest, (int)Math.Max(0, (sc.Now - r.Oldest).TotalDays),
                }).ToList(), p);
        }
        return (view, kpis, charts, table);
    }

    // ================================================================== accounts

    private static readonly string[] AccountSorts = ["createdat", "name", "role"];

    private async Task<(string, List<KpiDto>, List<ChartDto>, TableDto?)> AccountsAsync(ReportScope sc, Paging p, CancellationToken ct)
    {
        SortCheck(sc, AccountSorts);
        var users = sc.Users();

        var a = await users.GroupBy(_ => 1).Select(g => new
        {
            Total = g.Count(),
            Students = g.Count(u => u.RoleID == Role.Student),
            Trainers = g.Count(u => u.RoleID == Role.Trainer),
            Admins = g.Count(u => u.RoleID == Role.Admin),
            Pending = g.Count(u => (u.Student != null && !u.Student.IsAccepted) || (u.Trainer != null && !u.Trainer.IsAccepted)),
            Inactive = g.Count(u => !u.IsActive && !((u.Student != null && !u.Student.IsAccepted) || (u.Trainer != null && !u.Trainer.IsAccepted))),
            Verified = g.Count(u => u.EmailVerifiedAt != null),
            Exempt = g.Count(u => u.EmailVerifiedAt == null && u.EmailVerificationExempt),
            StudentsApproved = g.Count(u => u.Student != null && u.Student.IsAccepted),
            StudentsPending = g.Count(u => u.Student != null && !u.Student.IsAccepted),
            TrainersApproved = g.Count(u => u.Trainer != null && u.Trainer.IsAccepted),
            TrainersPending = g.Count(u => u.Trainer != null && !u.Trainer.IsAccepted),
        }).FirstOrDefaultAsync(ct);

        var total = a?.Total ?? 0;
        var pending = a?.Pending ?? 0;
        var inactive = a?.Inactive ?? 0;
        var active = total - pending - inactive;
        var verified = a?.Verified ?? 0;
        var exempt = a?.Exempt ?? 0;

        // Approval figures are the CURRENT state of each profile; the data keeps no approval history or timestamps.
        var kpis = new List<KpiDto>
        {
            K("totalAccounts", total, "period"),
            K("studentAccounts", a?.Students ?? 0, "period"),
            K("trainerAccounts", a?.Trainers ?? 0, "period"),
            K("adminAccounts", a?.Admins ?? 0, "period"),
            K("activeAccounts", active, "period"),
            K("inactiveAccounts", inactive, "period"),
            K("pendingAccounts", pending, "period"),
            K("studentsApproved", a?.StudentsApproved ?? 0, "period"),
            K("studentsPending", a?.StudentsPending ?? 0, "period"),
            K("trainersApproved", a?.TrainersApproved ?? 0, "period"),
            K("trainersPending", a?.TrainersPending ?? 0, "period"),
            K("emailVerified", verified, "period"),
            K("emailUnverified", total - verified - exempt, "period"),
            K("emailExempt", exempt, "period"),
        };

        var charts = new List<ChartDto>
        {
            Cat("roles", "donut", [("student", a?.Students ?? 0), ("trainer", a?.Trainers ?? 0), ("admin", a?.Admins ?? 0)]),
            Cat("accountStatus", "donut", [("active", active), ("inactive", inactive), ("pending", pending)]),
            Cat("emailVerification", "donut", [("verified", verified), ("exempt", exempt), ("unverified", total - verified - exempt)]),
            Trend(sc, "registrationTrend",
                ("student", await DaysAsync(users.Where(u => u.RoleID == Role.Student).Select(u => u.CreatedAt), ct)),
                ("trainer", await DaysAsync(users.Where(u => u.RoleID == Role.Trainer).Select(u => u.CreatedAt), ct)),
                ("admin", await DaysAsync(users.Where(u => u.RoleID == Role.Admin).Select(u => u.CreatedAt), ct))),
        };

        var q = users;
        if (sc.F.Search != null)
        {
            var term = sc.F.Search;
            q = q.Where(u => (u.FirstName + " " + u.LastName).Contains(term) || u.UserName.Contains(term));
        }
        var count = await q.CountAsync(ct);
        if (p.All && count > p.MaxRows) throw TooLarge(p);

        var by = sc.F.SortBy?.ToLowerInvariant() ?? "createdat";
        var desc = Desc(sc, by == "createdat");
        var ordered = by switch
        {
            "name" => desc ? q.OrderByDescending(u => u.FirstName).ThenByDescending(u => u.LastName) : q.OrderBy(u => u.FirstName).ThenBy(u => u.LastName),
            "role" => desc ? q.OrderByDescending(u => u.RoleID) : q.OrderBy(u => u.RoleID),
            _ => desc ? q.OrderByDescending(u => u.CreatedAt) : q.OrderBy(u => u.CreatedAt),
        };
        var page = await ordered.ThenBy(u => u.Id).Skip(p.Skip).Take(p.Take).Select(u => new
        {
            u.Id, u.FirstName, u.LastName, u.UserName, u.RoleID, u.IsActive, u.CreatedAt,
            StudentAccepted = u.Student != null ? (bool?)u.Student.IsAccepted : null,
            TrainerAccepted = u.Trainer != null ? (bool?)u.Trainer.IsAccepted : null,
            Verified = u.EmailVerifiedAt != null, u.EmailVerificationExempt,
        }).ToListAsync(ct);

        // No e-mail, phone, password data or tokens are included in this report.
        var data = page.Select(u => new List<object?>
        {
            u.Id, FullName(u.FirstName, u.LastName), u.UserName, u.RoleID.ToString().ToLowerInvariant(),
            StatusOf((u.StudentAccepted ?? u.TrainerAccepted) ?? true, u.IsActive),
            u.Verified ? "verified" : u.EmailVerificationExempt ? "exempt" : "unverified", u.CreatedAt,
        }).ToList();
        var table = new TableDto(["id", "fullName", "userName", "role", "status", "emailVerification", "createdAt"], data, count,
            p.All ? 1 : p.Page, p.All ? Math.Max(count, 1) : p.PageSize);
        return ("main", kpis, charts, table);
    }
}
