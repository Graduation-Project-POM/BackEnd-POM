using Microsoft.EntityFrameworkCore;
using MIO.Core.Interfaces;

namespace MIO.Infrastructure.Services;

/// <summary>
/// The single place that answers "who may do what in a contest". It keeps four
/// questions apart, because no single record proves all of them:
///
///  1. Eligibility — may this student take part now? Only through current membership
///     of a group assigned to the contest, with an accepted, active account. Neither a
///     legacy direct-enrollment row nor an earlier submission grants it.
///  2. Historical participation — has this student submitted a solution in the contest?
///     Derived from the submissions themselves; it survives removal from the group and
///     deactivation, and it never grants any right to take part.
///  3. Historical access — may a student look at their own earlier work? Yes, always
///     their own, including the statements of the problems they submitted to.
///  4. Management and grading — may this staff member manage or grade the contest?
///     An admin, the trainer who created it, or the trainer of a group it is assigned to.
/// </summary>
public class ContestAccessService(AppDbContext db, ICurrentUserService currentUser)
{
    private bool _trainerLoaded;
    private int? _trainerId;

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

    // ── 1. Eligibility ───────────────────────────────────────────────────────

    /// <summary>
    /// True when the student may take part in the contest right now: accepted, active,
    /// and currently a member of at least one group the contest is assigned to.
    /// </summary>
    public Task<bool> IsEligibleAsync(int contestId, int studentId) =>
        db.Students.AnyAsync(s =>
            s.Id == studentId &&
            s.IsAccepted &&
            s.User.IsActive &&
            // a profile left over from an earlier role does not count
            s.User.RoleID == MIO.Core.Enums.Role.Student &&
            db.GroupContests.Any(gc =>
                gc.ContestId == contestId &&
                gc.Group.GroupStudents.Any(gs => gs.StudentId == studentId)));

    /// <summary>
    /// Serializes "check eligibility, then write a submission" against "remove the student
    /// from a group". Submissions take the lock shared (they do not block each other);
    /// a removal takes it exclusive, so it waits for submissions already being written and
    /// every later submission sees the removal. Must be called inside a transaction; the
    /// lock is released when that transaction ends.
    /// </summary>
    public async Task AcquireParticipationLockAsync(int studentId, bool exclusive)
    {
        var resource = $"pmo:contest-participation:{studentId}";
        var mode = exclusive ? "Exclusive" : "Shared";
        await db.Database.ExecuteSqlInterpolatedAsync($@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = {mode}, @LockOwner = 'Transaction', @LockTimeout = 15000;
IF @result < 0 THROW 51000, 'Could not acquire the contest participation lock.', 1;");
    }

    // ── 2. Historical participation ──────────────────────────────────────────

    /// <summary>A student is a participant of a contest once they have a submission in it.</summary>
    public Task<bool> HasParticipatedAsync(int contestId, int studentId) =>
        db.ProblemStudents.AnyAsync(ps => ps.ContestId == contestId && ps.StudentId == studentId);

    /// <summary>The participants of a contest: each student with a submission in it, once.</summary>
    public IQueryable<int> ParticipantIds(int contestId) =>
        db.ProblemStudents
            .Where(ps => ps.ContestId == contestId)
            .Select(ps => ps.StudentId)
            .Distinct();

    // ── 4. Management and grading ────────────────────────────────────────────

    /// <summary>
    /// Admin; or the trainer who created the contest; or the trainer of a group the
    /// contest is currently assigned to.
    /// </summary>
    public async Task<bool> CanManageAsync(int contestId, int? contestTrainerId)
    {
        if (IsAdmin) return true;

        var myTrainerId = await CurrentTrainerIdAsync();
        if (myTrainerId == null) return false;
        if (contestTrainerId == myTrainerId) return true;

        return await db.GroupContests
            .AnyAsync(gc => gc.ContestId == contestId && gc.Group.TrainerId == myTrainerId);
    }

    /// <summary>Grading follows management; when grading is allowed in time is decided by the contest's state.</summary>
    public Task<bool> CanGradeAsync(int contestId, int? contestTrainerId) =>
        CanManageAsync(contestId, contestTrainerId);
}
