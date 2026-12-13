using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MIO.Core.DTOs.ReportDTOs;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO2.Core.Entities;

namespace MIO.Infrastructure.Services;

/// <summary>Which timestamp the reporting period applies to.</summary>
internal enum PeriodOn { None, Submitted, Graded }

/// <summary>
/// Builds the read-only, filtered base queries every report is made from, so the same filter means the same thing
/// in every section. Eligibility rules mirror <see cref="StudentStatistics"/> (cancelled contests never count; bank
/// submissions count once published) and exclude soft-deleted contests and problems.
///
/// Account status (one definition for students and trainers):
///   pending  = the profile is not accepted (IsAccepted = false);
///   inactive = accepted but the user is deactivated (IsActive = false);
///   active   = accepted and IsActive.
/// </summary>
internal sealed class ReportScope
{
    public const int MaxText = 100;
    public const int MaxSpanDays = 1830;

    private readonly AppDbContext _db;
    public ReportFilter F { get; }
    public DateTime Now { get; }
    public DateTime? FromUtc { get; }
    public DateTime? ToUtcExclusive { get; }

    public ReportScope(AppDbContext db, ReportFilter filter, DateTime nowUtc)
    {
        _db = db;
        F = Normalize(filter);
        Now = nowUtc;
        FromUtc = F.From?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        ToUtcExclusive = F.To?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
    }

    public bool HasPeriod => FromUtc != null || ToUtcExclusive != null;

    public ReportPeriodDto Period => new(FromUtc, ToUtcExclusive, Granularity);

    /// <summary>"day" for a closed period of at most 92 days (or a recent open one), otherwise "month".</summary>
    public string Granularity
    {
        get
        {
            if (FromUtc == null) return "month";
            var end = ToUtcExclusive ?? Now.Date.AddDays(1);
            return (end - FromUtc.Value).TotalDays <= 92 ? "day" : "month";
        }
    }

    private static ReportFilter Normalize(ReportFilter f)
    {
        static string? Clean(string? v, string name)
        {
            var t = v?.Trim();
            if (string.IsNullOrEmpty(t)) return null;
            if (t.Length > MaxText)
                throw new AppException("INVALID_FILTER", $"{name} is too long.", StatusCodes.Status400BadRequest);
            return t;
        }

        static void Id(int? v, string name)
        {
            if (v is <= 0)
                throw new AppException("INVALID_FILTER", $"{name} is invalid.", StatusCodes.Status400BadRequest);
        }

        if (f.From != null && f.To != null && f.From > f.To)
            throw new AppException("INVALID_DATE_RANGE", "The start date is after the end date.", StatusCodes.Status400BadRequest);
        if (f.From != null && f.To != null && f.To.Value.DayNumber - f.From.Value.DayNumber > MaxSpanDays)
            throw new AppException("INVALID_DATE_RANGE", "The date range is too long.", StatusCodes.Status400BadRequest);

        Id(f.GroupId, "groupId");
        Id(f.TrainerId, "trainerId");
        Id(f.ContestId, "contestId");

        var status = Clean(f.AccountStatus, "accountStatus")?.ToLowerInvariant();
        if (status is not (null or "active" or "inactive" or "pending"))
            throw new AppException("INVALID_FILTER", "accountStatus must be active, inactive or pending.", StatusCodes.Status400BadRequest);

        if (f.Difficulty != null && !Enum.IsDefined(f.Difficulty.Value))
            throw new AppException("INVALID_FILTER", "difficulty is invalid.", StatusCodes.Status400BadRequest);

        var dir = Clean(f.SortDir, "sortDir")?.ToLowerInvariant();
        if (dir is not (null or "asc" or "desc"))
            throw new AppException("INVALID_SORT", "sortDir must be asc or desc.", StatusCodes.Status400BadRequest);

        return new ReportFilter
        {
            From = f.From,
            To = f.To,
            City = Clean(f.City, "city"),
            School = Clean(f.School, "school"),
            Grade = Clean(f.Grade, "grade"),
            GroupId = f.GroupId,
            TrainerId = f.TrainerId,
            ContestId = f.ContestId,
            AccountStatus = status,
            Topic = Clean(f.Topic, "topic"),
            Difficulty = f.Difficulty,
            View = Clean(f.View, "view")?.ToLowerInvariant(),
            Search = Clean(f.Search, "search"),
            SortBy = Clean(f.SortBy, "sortBy"),
            SortDir = dir,
            Page = f.Page,
            PageSize = f.PageSize,
        };
    }

    public IQueryable<T> InPeriod<T>(IQueryable<T> q, System.Linq.Expressions.Expression<Func<T, DateTime>> at)
    {
        if (FromUtc != null)
        {
            var from = FromUtc.Value;
            q = q.Where(Compose(at, d => d >= from));
        }
        if (ToUtcExclusive != null)
        {
            var to = ToUtcExclusive.Value;
            q = q.Where(Compose(at, d => d < to));
        }
        return q;
    }

    public IQueryable<T> InPeriodN<T>(IQueryable<T> q, System.Linq.Expressions.Expression<Func<T, DateTime?>> at)
    {
        if (FromUtc != null)
        {
            var from = FromUtc.Value;
            q = q.Where(Compose(at, d => d >= from));
        }
        if (ToUtcExclusive != null)
        {
            var to = ToUtcExclusive.Value;
            q = q.Where(Compose(at, d => d < to));
        }
        return q;
    }

    private static System.Linq.Expressions.Expression<Func<T, bool>> Compose<T, V>(
        System.Linq.Expressions.Expression<Func<T, V>> selector,
        System.Linq.Expressions.Expression<Func<V, bool>> predicate)
    {
        var body = new Replace(predicate.Parameters[0], selector.Body).Visit(predicate.Body)!;
        return System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(body, selector.Parameters);
    }

    private sealed class Replace(System.Linq.Expressions.ParameterExpression from, System.Linq.Expressions.Expression to)
        : System.Linq.Expressions.ExpressionVisitor
    {
        protected override System.Linq.Expressions.Expression VisitParameter(System.Linq.Expressions.ParameterExpression node)
            => node == from ? to : base.VisitParameter(node);
    }

    // ------------------------------------------------------------------ students

    private bool StudentFilterApplies(bool includeTrainer) =>
        F.City != null || F.School != null || F.Grade != null || F.GroupId != null ||
        F.AccountStatus != null || (includeTrainer && F.TrainerId != null);

    /// <summary>Students matching the student-level filters. A trainer filter means "members of that trainer's groups".</summary>
    public IQueryable<Student> Students(bool includeTrainer = true, bool includeContest = true)
    {
        var q = _db.Students.AsNoTracking().Where(s => s.User.RoleID == Role.Student);
        if (F.City != null) { var v = F.City; q = q.Where(s => s.City == v); }
        if (F.School != null) { var v = F.School; q = q.Where(s => s.SchoolName == v); }
        if (F.Grade != null) { var v = F.Grade; q = q.Where(s => s.GradeLevel == v); }
        if (F.GroupId != null)
        {
            var g = F.GroupId.Value;
            q = q.Where(s => _db.GroupStudents.Any(gs => gs.GroupId == g && gs.StudentId == s.Id));
        }
        if (includeTrainer && F.TrainerId != null)
        {
            var t = F.TrainerId.Value;
            q = q.Where(s => _db.GroupStudents.Any(gs => gs.StudentId == s.Id && gs.Group.TrainerId == t));
        }
        if (includeContest && F.ContestId != null)
        {
            var c = F.ContestId.Value;
            q = q.Where(s => _db.ProblemStudents.Any(ps => ps.ContestId == c && ps.StudentId == s.Id));
        }
        q = F.AccountStatus switch
        {
            "pending" => q.Where(s => !s.IsAccepted),
            "inactive" => q.Where(s => s.IsAccepted && !s.User.IsActive),
            "active" => q.Where(s => s.IsAccepted && s.User.IsActive),
            _ => q,
        };
        return q;
    }

    /// <summary>Students who can be expected to take part: accepted and active.</summary>
    public IQueryable<Student> EligibleStudents() => Students().Where(s => s.IsAccepted && s.User.IsActive);

    // ------------------------------------------------------------------ submissions

    /// <summary>
    /// Contest submissions (ProblemStudent rows) of non-cancelled, non-deleted contests. Drafts are included;
    /// callers add IsPublished where only submitted work counts.
    /// </summary>
    public IQueryable<ProblemStudent> ContestSubs(PeriodOn on = PeriodOn.Submitted)
    {
        var q = _db.ProblemStudents.AsNoTracking()
            .Where(ps => ps.Contest.Status != ContestStatus.Cancelled && !ps.Contest.IsDeleted);
        if (StudentFilterApplies(includeTrainer: false))
        {
            var students = Students(includeTrainer: false, includeContest: false);
            q = q.Where(ps => students.Any(s => s.Id == ps.StudentId));
        }
        if (F.ContestId != null) { var c = F.ContestId.Value; q = q.Where(ps => ps.ContestId == c); }
        if (F.GroupId != null)
        {
            var g = F.GroupId.Value;
            q = q.Where(ps => _db.GroupContests.Any(gc => gc.GroupId == g && gc.ContestId == ps.ContestId));
        }
        if (F.TrainerId != null) { var t = F.TrainerId.Value; q = q.Where(ps => ps.Contest.TrainerId == t); }
        if (F.Difficulty != null) { var d = F.Difficulty.Value; q = q.Where(ps => ps.Problem.Difficulty == d); }
        if (F.Topic != null) { var tp = F.Topic; q = q.Where(ps => ps.Problem.Topic == tp); }
        return on switch
        {
            PeriodOn.Submitted => InPeriod(q, ps => ps.SubmittedAt),
            PeriodOn.Graded => InPeriodN(q.Where(ps => ps.GradedAt != null), ps => ps.GradedAt),
            _ => q,
        };
    }

    /// <summary>Bank submissions of non-deleted problems (drafts included). A contest filter excludes the bank entirely.</summary>
    public IQueryable<ProblemBankSubmission> BankSubs(PeriodOn on = PeriodOn.Submitted)
    {
        var q = _db.ProblemBankSubmissions.AsNoTracking().Where(b => !b.Problem.IsDeleted);
        if (F.ContestId != null) return q.Where(_ => false);
        if (StudentFilterApplies(includeTrainer: false))
        {
            var students = Students(includeTrainer: false, includeContest: false);
            q = q.Where(b => students.Any(s => s.Id == b.StudentId));
        }
        if (F.TrainerId != null) { var t = F.TrainerId.Value; q = q.Where(b => b.Problem.TrainerID == t); }
        if (F.Difficulty != null) { var d = F.Difficulty.Value; q = q.Where(b => b.Problem.Difficulty == d); }
        if (F.Topic != null) { var tp = F.Topic; q = q.Where(b => b.Problem.Topic == tp); }
        return on == PeriodOn.Submitted ? InPeriod(q, b => b.SubmittedAt) : q;
    }

    // ------------------------------------------------------------------ catalog entities

    public IQueryable<Trainer> Trainers()
    {
        var q = _db.Trainers.AsNoTracking().Where(t => t.User.RoleID == Role.Trainer);
        if (F.TrainerId != null) { var t = F.TrainerId.Value; q = q.Where(x => x.Id == t); }
        return F.AccountStatus switch
        {
            "pending" => q.Where(t => !t.IsAccepted),
            "inactive" => q.Where(t => t.IsAccepted && !t.User.IsActive),
            "active" => q.Where(t => t.IsAccepted && t.User.IsActive),
            _ => q,
        };
    }

    public IQueryable<Group> Groups()
    {
        var q = _db.Groups.AsNoTracking();
        if (F.GroupId != null) { var g = F.GroupId.Value; q = q.Where(x => x.Id == g); }
        if (F.TrainerId != null) { var t = F.TrainerId.Value; q = q.Where(x => x.TrainerId == t); }
        if (F.ContestId != null)
        {
            var c = F.ContestId.Value;
            q = q.Where(x => x.GroupContests.Any(gc => gc.ContestId == c));
        }
        return q;
    }

    /// <summary>Non-deleted contests; with a period, the contests that START inside it.</summary>
    public IQueryable<Contest> Contests(bool applyPeriod = true)
    {
        var q = _db.Contests.AsNoTracking().Where(c => !c.IsDeleted);
        if (F.ContestId != null) { var id = F.ContestId.Value; q = q.Where(c => c.Id == id); }
        if (F.TrainerId != null) { var t = F.TrainerId.Value; q = q.Where(c => c.TrainerId == t); }
        if (F.GroupId != null)
        {
            var g = F.GroupId.Value;
            q = q.Where(c => _db.GroupContests.Any(gc => gc.GroupId == g && gc.ContestId == c.Id));
        }
        if (F.Difficulty != null) { var d = F.Difficulty.Value; q = q.Where(c => c.Difficulty == d); }
        return applyPeriod ? InPeriod(q, c => c.StartAt) : q;
    }

    /// <summary>Non-deleted problems (every version is its own row).</summary>
    public IQueryable<Problem> Problems()
    {
        var q = _db.Problems.AsNoTracking().Where(p => !p.IsDeleted);
        if (F.TrainerId != null) { var t = F.TrainerId.Value; q = q.Where(p => p.TrainerID == t); }
        if (F.Difficulty != null) { var d = F.Difficulty.Value; q = q.Where(p => p.Difficulty == d); }
        if (F.Topic != null) { var tp = F.Topic; q = q.Where(p => p.Topic == tp); }
        if (F.ContestId != null) { var c = F.ContestId.Value; q = q.Where(p => p.Contests.Any(x => x.Id == c)); }
        return q;
    }

    /// <summary>Accounts of every role. Only the account-status and registration-date filters apply.</summary>
    public IQueryable<User> Users()
    {
        var q = _db.Users.AsNoTracking();
        q = InPeriod(q, u => u.CreatedAt);
        return F.AccountStatus switch
        {
            "pending" => q.Where(u => (u.Student != null && !u.Student.IsAccepted) || (u.Trainer != null && !u.Trainer.IsAccepted)),
            "inactive" => q.Where(u => !u.IsActive &&
                !((u.Student != null && !u.Student.IsAccepted) || (u.Trainer != null && !u.Trainer.IsAccepted))),
            "active" => q.Where(u => u.IsActive &&
                !((u.Student != null && !u.Student.IsAccepted) || (u.Trainer != null && !u.Trainer.IsAccepted))),
            _ => q,
        };
    }
}
