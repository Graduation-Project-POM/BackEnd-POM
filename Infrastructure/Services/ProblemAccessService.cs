using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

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

    public async Task<bool> TrainerManagesContestContainingAsync(int problemId, int? trainerId)
    {
        if (trainerId == null) return false;
        return await db.Contests
            .AnyAsync(c => !c.IsDeleted && c.Problems.Any(p => p.ID == problemId) &&
                           (c.TrainerId == trainerId ||
                            db.GroupContests.Any(gc => gc.ContestId == c.Id && gc.Group.TrainerId == trainerId)));
    }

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

    public async Task<Problem> GetViewableAsync(int problemId)
    {
        var problem = await db.Problems.AsNoTracking().FirstOrDefaultAsync(p => p.ID == problemId);
        if (problem == null || !await CanViewAsync(problem))
            throw NotFound(problemId);
        return problem;
    }

    public async Task<bool> StudentHasOwnSubmissionAsync(int problemId, int studentId) =>
        await db.ProblemStudents.AnyAsync(s => s.ProblemId == problemId && s.StudentId == studentId) ||
        await db.ProblemBankSubmissions.AnyAsync(s => s.ProblemId == problemId && s.StudentId == studentId);

    public static bool TrainerMayAttach(Problem problem, int? trainerId) =>
        !problem.IsDeleted &&
        ((trainerId != null && problem.TrainerID == trainerId) ||
         (problem.IsBankProblem && problem.IsBankVisible && problem.IsPublished));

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
