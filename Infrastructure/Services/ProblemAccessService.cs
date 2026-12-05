using Microsoft.EntityFrameworkCore;
using MIO.Core.Interfaces;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>
/// The single definition of "may the current user see this problem".
/// Every endpoint that receives a problem id uses it, so an unpublished,
/// bank-hidden, contest-only or deleted problem is invisible through all of them
/// in the same way.
/// </summary>
public class ProblemAccessService(AppDbContext db, ICurrentUserService currentUser)
{
    private bool _trainerLoaded;
    private int? _trainerId;
    private bool _studentLoaded;
    private int? _studentId;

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

    public static AppException NotFound(int problemId) =>
        new($"Problem with ID {problemId} not found", StatusCodes.Status404NotFound);
}
