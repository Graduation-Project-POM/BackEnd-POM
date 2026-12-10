using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>
/// The single place for the rules that depend on a problem:
///  - visibility: may the current user see this problem;
///  - protection: is its content frozen because a contest relies on it;
///  - active-contest restriction: must its problem-bank solutions and discussion be
///    hidden from the current student because they are sitting a contest that uses it;
///  - comment moderation: may the current user remove other people's comments on it.
/// Every endpoint that receives a problem id goes through here, so each rule has one
/// definition and cannot be bypassed through a different route.
/// </summary>
public class ProblemAccessService(AppDbContext db, ICurrentUserService currentUser, TimeProvider time)
{
    private bool _trainerLoaded;
    private int? _trainerId;
    private bool _studentLoaded;
    private int? _studentId;
    private HashSet<int>? _bankRestricted;

    public bool IsAdmin => currentUser.Role == "Admin";
    public bool IsTrainer => currentUser.Role == "Trainer";
    public bool IsStudent => currentUser.Role == "Student";

    /// <summary>Trainer profile id of the current user; null unless the user is a trainer with a profile.</summary>
    public async Task<int?> CurrentTrainerIdAsync()
    {
        if (!_trainerLoaded)
        {
            _trainerId = IsTrainer
                ? await db.Trainers.Where(t => t.UserId == currentUser.UserId).Select(t => (int?)t.Id).FirstOrDefaultAsync()
                : null;
            _trainerLoaded = true;
        }
        return _trainerId;
    }

    /// <summary>Student profile id of the current user; null unless the user is a student with a profile.</summary>
    public async Task<int?> CurrentStudentIdAsync()
    {
        if (!_studentLoaded)
        {
            _studentId = IsStudent
                ? await db.Students.Where(s => s.UserId == currentUser.UserId).Select(s => (int?)s.Id).FirstOrDefaultAsync()
                : null;
            _studentLoaded = true;
        }
        return _studentId;
    }

    // ── Visibility ───────────────────────────────────────────────────────────

    /// <summary>
    /// True when the trainer manages at least one non-archived contest that contains the
    /// problem: a contest they created, or one assigned to a group they lead.
    /// </summary>
    public async Task<bool> TrainerManagesContestContainingAsync(int problemId, int? trainerId)
    {
        if (trainerId == null) return false;
        return await db.Contests
            .AnyAsync(c => !c.IsDeleted && c.Problems.Any(p => p.ID == problemId) &&
                           (c.TrainerId == trainerId ||
                            db.GroupContests.Any(gc => gc.ContestId == c.Id && gc.Group.TrainerId == trainerId)));
    }

    /// <summary>
    /// Visibility of a problem for the current user:
    ///  - deleted problems are visible to nobody here;
    ///  - an admin sees every other problem;
    ///  - a trainer sees problems they own, problems in contests they manage, and
    ///    published, bank-visible bank problems;
    ///  - a student sees only published, bank-visible bank problems. Contest problems
    ///    reach students through the contest endpoints, not through this rule.
    /// </summary>
    public async Task<bool> CanViewAsync(Problem problem)
    {
        if (problem.IsDeleted) return false;
        if (IsAdmin) return true;

        var myTrainerId = await CurrentTrainerIdAsync();
        var owns = myTrainerId != null && problem.TrainerID == myTrainerId;
        var manages = await TrainerManagesContestContainingAsync(problem.ID, myTrainerId);

        if (!problem.IsBankProblem && !owns && !manages) return false;
        if (IsStudent && !problem.IsPublished) return false;
        if (IsTrainer && !problem.IsPublished && !owns && !manages) return false;
        if (!problem.IsBankVisible && !owns && !manages) return false;

        return true;
    }

    /// <summary>Loads a problem the current user may see, or throws the same 404 as an unknown id.</summary>
    public async Task<Problem> GetViewableAsync(int problemId)
    {
        var problem = await db.Problems.AsNoTracking().FirstOrDefaultAsync(p => p.ID == problemId);
        if (problem == null || !await CanViewAsync(problem))
            throw NotFound(problemId);
        return problem;
    }

    /// <summary>
    /// "Own history": a student keeps access to a problem they have submitted a solution to
    /// (in the bank or in a contest), limited to their own work, even if the problem is no
    /// longer visible to them otherwise.
    /// </summary>
    public async Task<bool> StudentHasOwnSubmissionAsync(int problemId, int studentId) =>
        await db.ProblemStudents.AnyAsync(s => s.ProblemId == problemId && s.StudentId == studentId) ||
        await db.ProblemBankSubmissions.AnyAsync(s => s.ProblemId == problemId && s.StudentId == studentId);

    /// <summary>Problems a non-admin trainer may attach to a contest: their own, or published bank problems.</summary>
    public static bool TrainerMayAttach(Problem problem, int? trainerId) =>
        !problem.IsDeleted &&
        ((trainerId != null && problem.TrainerID == trainerId) ||
         (problem.IsBankProblem && problem.IsBankVisible && problem.IsPublished));

    // ── Protection (frozen content) ──────────────────────────────────────────

    /// <summary>
    /// Problems whose content is frozen because a contest relies on it. A contest protects
    /// its problems when participants could have seen them:
    ///  - it has started (running or ended) and was not cancelled; or
    ///  - it was cancelled after it started; or
    ///  - it was cancelled and the time of cancellation is unknown (conservative).
    /// A contest cancelled before its start (with a recorded time) protects nothing, and an
    /// upcoming contest does not either. Archiving a contest changes none of this: archived
    /// contests are included on purpose.
    /// </summary>
    private IQueryable<int> ProtectedProblemIds()
    {
        var now = time.GetUtcNow().UtcDateTime;
        return db.Contests
            .Where(c =>
                (c.Status != ContestStatus.Cancelled && c.StartAt <= now) ||
                (c.Status == ContestStatus.Cancelled && (c.CancelledAt == null || c.CancelledAt >= c.StartAt)))
            .SelectMany(c => c.Problems.Select(p => p.ID));
    }

    public Task<bool> IsProtectedAsync(int problemId) =>
        ProtectedProblemIds().AnyAsync(id => id == problemId);

    public async Task<HashSet<int>> ProtectedAmongAsync(IReadOnlyCollection<int> problemIds)
    {
        if (problemIds.Count == 0) return [];
        var ids = await ProtectedProblemIds().Where(id => problemIds.Contains(id)).Distinct().ToListAsync();
        return ids.ToHashSet();
    }

    public static AppException Protected() =>
        new("PROBLEM_PROTECTED",
            "This problem was used in a contest, so it can no longer be changed or deleted. " +
            "Create a new version to make changes.",
            StatusCodes.Status409Conflict);

    // ── Active-contest restriction on problem-bank content ───────────────────

    /// <summary>
    /// Problems whose problem-bank solutions and discussion are hidden from the current
    /// student right now: the problems of every running, non-cancelled contest the student
    /// is eligible for (accepted, active, member of a group the contest is assigned to).
    /// Empty for anyone who is not a student. The restriction ends by itself when no such
    /// contest is running any more.
    /// </summary>
    public async Task<HashSet<int>> BankRestrictedProblemIdsAsync()
    {
        if (_bankRestricted != null) return _bankRestricted;

        var studentId = await CurrentStudentIdAsync();
        if (studentId == null)
            return _bankRestricted = [];

        var canTakePart = await db.Students.AnyAsync(s => s.Id == studentId && s.IsAccepted && s.User.IsActive);
        if (!canTakePart)
            return _bankRestricted = [];

        var now = time.GetUtcNow().UtcDateTime;
        var ids = await db.Contests
            .Where(c => !c.IsDeleted &&
                        c.Status != ContestStatus.Cancelled &&
                        c.StartAt <= now && now < c.EndAt &&
                        db.GroupContests.Any(gc => gc.ContestId == c.Id &&
                                                   gc.Group.GroupStudents.Any(gs => gs.StudentId == studentId)))
            .SelectMany(c => c.Problems.Select(p => p.ID))
            .Distinct()
            .ToListAsync();

        return _bankRestricted = ids.ToHashSet();
    }

    public async Task<bool> IsBankRestrictedAsync(int problemId) =>
        (await BankRestrictedProblemIdsAsync()).Contains(problemId);

    /// <summary>Refuses access to problem-bank solutions or discussion while the restriction applies.</summary>
    public async Task EnsureBankNotRestrictedAsync(int problemId)
    {
        if (await IsBankRestrictedAsync(problemId))
            throw BankRestricted();
    }

    public static AppException BankRestricted() =>
        new("RESTRICTED_DURING_CONTEST",
            "This problem is part of a contest you are taking part in. Its problem-bank solutions and " +
            "discussion are unavailable until the contest is over.",
            StatusCodes.Status403Forbidden);

    // ── Comment moderation ───────────────────────────────────────────────────

    /// <summary>
    /// May the current user remove other people's comments on this problem? An admin always;
    /// a trainer only on a problem they own or one in a contest they manage; nobody else.
    /// </summary>
    public async Task<bool> CanModerateCommentsAsync(int problemId)
    {
        if (IsAdmin) return true;
        if (!IsTrainer) return false;

        var myTrainerId = await CurrentTrainerIdAsync();
        if (myTrainerId == null) return false;

        var owns = await db.Problems.AnyAsync(p => p.ID == problemId && p.TrainerID == myTrainerId);
        return owns || await TrainerManagesContestContainingAsync(problemId, myTrainerId);
    }

    public static AppException NotFound(int problemId) =>
        new($"Problem with ID {problemId} not found", StatusCodes.Status404NotFound);
}
