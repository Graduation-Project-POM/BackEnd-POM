using Microsoft.EntityFrameworkCore;
using MIO.Core.Interfaces;

namespace MIO.Infrastructure.Services;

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

    public Task<bool> IsEligibleAsync(int contestId, int studentId) =>
        db.Students.AnyAsync(s =>
            s.Id == studentId &&
            s.IsAccepted &&
            s.User.IsActive &&
            s.User.RoleID == MIO.Core.Enums.Role.Student &&
            db.GroupContests.Any(gc =>
                gc.ContestId == contestId &&
                gc.Group.GroupStudents.Any(gs => gs.StudentId == studentId)));

    public async Task AcquireParticipationLockAsync(int studentId, bool exclusive)
    {
        var resource = $"pmo:contest-participation:{studentId}";
        var mode = exclusive ? "Exclusive" : "Shared";
        await db.Database.ExecuteSqlInterpolatedAsync($@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = {mode}, @LockOwner = 'Transaction', @LockTimeout = 15000;
IF @result < 0 THROW 51000, 'Could not acquire the contest participation lock.', 1;");
    }

    public Task<bool> HasParticipatedAsync(int contestId, int studentId) =>
        db.ProblemStudents.AnyAsync(ps => ps.ContestId == contestId && ps.StudentId == studentId);

    public IQueryable<int> ParticipantIds(int contestId) =>
        db.ProblemStudents
            .Where(ps => ps.ContestId == contestId)
            .Select(ps => ps.StudentId)
            .Distinct();

    public async Task<bool> CanManageAsync(int contestId, int? contestTrainerId)
    {
        if (IsAdmin) return true;

        var myTrainerId = await CurrentTrainerIdAsync();
        if (myTrainerId == null) return false;
        if (contestTrainerId == myTrainerId) return true;

        return await db.GroupContests
            .AnyAsync(gc => gc.ContestId == contestId && gc.Group.TrainerId == myTrainerId);
    }

    public Task<bool> CanGradeAsync(int contestId, int? contestTrainerId) =>
        CanManageAsync(contestId, contestTrainerId);
}
