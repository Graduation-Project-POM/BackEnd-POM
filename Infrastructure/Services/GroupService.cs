using Microsoft.EntityFrameworkCore;
using MIO.Core.Settings;
using MIO.Core.DTOs;
using MIO.Core.Entities;
using MIO.Core.Interfaces;
using MIO.Core.DTOs.GroupDTOs;
using MIO2.Core.Entities;

namespace MIO.Infrastructure.Services;

public class GroupService(AppDbContext db, ICurrentUserService currentUser, TimeProvider time, ContestAccessService contestAccess,
    MIO.Infrastructure.Media.MediaService media, StudentStatistics stats) : IGroupService
{
    private bool ShowTrainerEmail => currentUser.Role != "Student";

    public async Task<IEnumerable<GroupResponseDto>> GetAllAsync(bool includeArchived = false)
    {
        var showTrainerEmail = ShowTrainerEmail;
        var isAdmin = currentUser.Role == "Admin";

        var trainerId = await db.Trainers
            .Where(t => t.UserId == currentUser.UserId)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

        var query = db.Groups.Where(g => includeArchived || !g.IsArchived);

        if (!isAdmin)
        {
            if (trainerId == null)
                return [];

            query = query.Where(g => g.TrainerId == trainerId);
        }

        return await query
            .Select(g => new GroupResponseDto(
                g.Id, g.Name, g.Description, g.StartDate, g.TrainerId ?? 0, g.GroupStudents.Count,
                g.Trainer != null ? ((g.Trainer.User.FirstName + " " + g.Trainer.User.LastName).Trim()) : null,
                g.Trainer != null && showTrainerEmail ? g.Trainer.User.Email : null,
                g.Trainer != null ? g.Trainer.Specialization : null,
                g.IsArchived, g.ArchivedAt))
            .ToListAsync();
    }

    public async Task<GroupResponseDto> GetByIdAsync(int id)
    {
        var showTrainerEmail = ShowTrainerEmail;
        var group = await db.Groups
            .Where(g => g.Id == id)
            .Select(g => new GroupResponseDto(
                g.Id, g.Name, g.Description, g.StartDate, g.TrainerId ?? 0, g.GroupStudents.Count,
                g.Trainer != null ? ((g.Trainer.User.FirstName + " " + g.Trainer.User.LastName).Trim()) : null,
                g.Trainer != null && showTrainerEmail ? g.Trainer.User.Email : null,
                g.Trainer != null ? g.Trainer.Specialization : null,
                g.IsArchived, g.ArchivedAt))
            .FirstOrDefaultAsync();

        if (group is null)
            throw new AppException($"Group with ID {id} not found", StatusCodes.Status404NotFound);

        await EnsureCanViewGroupAsync(id);
        return group;
    }

    public async Task<GroupResponseDto> CreateAsync(CreateGroupDto dto)
    {
        int? trainerId = null;
        if (currentUser.Role == "Trainer")
        {
            trainerId = await CurrentTrainerIdAsync();
            if (trainerId == null)
                throw new AppException("You must be a Trainer to create a group", StatusCodes.Status403Forbidden);
        }
        else if (dto.TrainerId > 0)
        {
            bool trainerExists = await db.Trainers.AnyAsync(t => t.Id == dto.TrainerId && t.User.RoleID == MIO.Core.Enums.Role.Trainer);
            if (!trainerExists)
                throw new AppException($"Trainer with ID {dto.TrainerId} not found", StatusCodes.Status404NotFound);
            trainerId = dto.TrainerId;
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        if (trainerId is int owner)
            await LockTrainerAccountAsync(owner);

        var group = new Group
        {
            Name = dto.Name,
            Description = dto.Description,
            TrainerId = trainerId,
            StartDate = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime)
        };

        db.Groups.Add(group);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        var trainer = group.TrainerId is null
            ? null
            : await db.Trainers
                .Where(tr => tr.Id == group.TrainerId)
                .Select(tr => new
                {
                    Name = (tr.User.FirstName + " " + tr.User.LastName).Trim(),
                    tr.User.Email,
                    tr.Specialization,
                })
                .FirstOrDefaultAsync();

        return new GroupResponseDto(
            group.Id, group.Name, group.Description, group.StartDate, group.TrainerId ?? 0, 0,
            trainer?.Name, trainer?.Email, trainer?.Specialization);
    }

    public async Task<bool> UpdateAsync(int id, UpdateGroupDto dto)
    {
        var group = await db.Groups.FindAsync(id);
        if (group is null)
            throw new AppException($"Group with ID {id} not found", StatusCodes.Status404NotFound);

        await EnsureCanManageGroupAsync(id);

        group.Name = dto.Name;
        group.Description = dto.Description;

        if (dto.TrainerId is int newTrainerId && newTrainerId > 0 && newTrainerId != group.TrainerId)
        {
            if (currentUser.Role != "Admin")
                throw new AppException("Only an admin can change a group's trainer.", StatusCodes.Status403Forbidden);

            bool trainerExists = await db.Trainers.AnyAsync(t => t.Id == newTrainerId && t.User.RoleID == MIO.Core.Enums.Role.Trainer);
            if (!trainerExists)
                throw new AppException($"Trainer with ID {newTrainerId} not found", StatusCodes.Status404NotFound);

            await using var transaction = await db.Database.BeginTransactionAsync();
            await LockTrainerAccountAsync(newTrainerId);
            group.TrainerId = newTrainerId;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return true;
        }

        await db.SaveChangesAsync();
        return true;
    }

    private async Task LockTrainerAccountAsync(int trainerId)
    {
        var userId = await db.Trainers.Where(t => t.Id == trainerId).Select(t => (int?)t.UserId).FirstOrDefaultAsync();
        if (userId is int id)
        {
            await AccountTokenService.LockAccountAsync(db, id);
            await media.LockAccountWritesAsync([id]);
        }
        var stillTrainer = userId != null && await db.Trainers.AnyAsync(t =>
            t.Id == trainerId && t.User.RoleID == MIO.Core.Enums.Role.Trainer);
        if (!stillTrainer)
            throw new AppException($"Trainer with ID {trainerId} not found", StatusCodes.Status404NotFound);
    }

    public async Task<bool> DeleteAsync(int id)
    {
        var group = await db.Groups.FindAsync(id);
        if (group is null)
            throw new AppException($"Group with ID {id} not found", StatusCodes.Status404NotFound);

        await EnsureCanManageGroupAsync(id);

        var contests = await db.Contests
            .Where(c => !c.IsDeleted && db.GroupContests.Any(gc => gc.GroupId == id && gc.ContestId == c.Id))
            .ToListAsync();

        var now = time.GetUtcNow().UtcDateTime;

        var hasHistory = await db.Contests.AnyAsync(c =>
            db.GroupContests.Any(gc => gc.GroupId == id && gc.ContestId == c.Id) &&
            ((c.Status != MIO.Core.Enums.ContestStatus.Cancelled && c.EndAt <= now) ||
             (c.Status == MIO.Core.Enums.ContestStatus.Cancelled && (c.CancelledAt == null || c.CancelledAt >= c.StartAt))));

        if (contests.Any(contest => ContestLifecycle.GetStatus(contest, now) == MIO.Core.Enums.ContestStatus.Running))
            throw new AppException(
                "CONTEST_RUNNING",
                "This group has a running contest. Cancel the contest or wait until it ends before deleting the group.",
                StatusCodes.Status409Conflict);

        if (hasHistory)
            throw new AppException(
                "GROUP_HAS_HISTORY",
                "This group has contests with results, so it cannot be deleted.",
                StatusCodes.Status409Conflict);

        foreach (var contest in contests)
        {
            contest.IsDeleted = true;
            contest.DeletedAt = now;
        }

        db.Groups.Remove(group);
        await db.SaveChangesAsync();
        return true;
    }

    public async Task<bool> ArchiveAsync(int id)
    {
        var group = await db.Groups.FindAsync(id);
        if (group is null)
            throw new AppException($"Group with ID {id} not found", StatusCodes.Status404NotFound);

        await EnsureCanManageGroupAsync(id);

        if (group.IsArchived)
            return true;

        await using var transaction = await db.Database.BeginTransactionAsync();
        await stats.LockGroupsAsync([id]);
        await db.Entry(group).ReloadAsync();
        if (group.IsArchived)
            return true;

        var now = time.GetUtcNow().UtcDateTime;
        var open = await db.Contests
            .Where(c => !c.IsDeleted && c.Status != MIO.Core.Enums.ContestStatus.Cancelled && c.EndAt > now &&
                        db.GroupContests.Any(gc => gc.GroupId == id && gc.ContestId == c.Id))
            .Select(c => new { c.StartAt })
            .ToListAsync();

        if (open.Any(c => c.StartAt <= now))
            throw new AppException(
                "CONTEST_RUNNING",
                "This group has a running contest. Wait until it ends or cancel it before archiving the group.",
                StatusCodes.Status409Conflict);

        if (open.Count > 0)
            throw new AppException(
                "GROUP_HAS_UPCOMING_CONTESTS",
                "This group still has an upcoming contest. Move that contest to another group or archive it first.",
                StatusCodes.Status409Conflict);

        group.IsArchived = true;
        group.ArchivedAt = now;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return true;
    }

    private async Task EnsureGroupIsActiveAsync(int groupId)
    {
        if (await db.Groups.AnyAsync(g => g.Id == groupId && g.IsArchived))
            throw new AppException(
                "GROUP_ARCHIVED",
                "This group is archived and can no longer be changed.",
                StatusCodes.Status409Conflict);
    }

    public async Task<IEnumerable<GroupStudentDto>> GetStudentsAsync(int groupId)
    {
        bool groupExists = await db.Groups.AnyAsync(g => g.Id == groupId);
        if (!groupExists)
            throw new AppException($"Group with ID {groupId} not found", StatusCodes.Status404NotFound);

        await EnsureCanViewGroupAsync(groupId);

        var solved = await stats.GroupSolvedAsync(groupId);

        var members = await db.GroupStudents
            .Where(gs => gs.GroupId == groupId)
            .Select(gs => new { gs.StudentId, gs.Student.User.UserName, gs.Student.User.FirstName, gs.Student.User.LastName, gs.JoinDate })
            .ToListAsync();

        var realNames = currentUser.Role is "Admin" or "Trainer";
        return members
            .Select(m => new GroupStudentDto(
                m.StudentId,
                realNames ? (m.FirstName + " " + m.LastName).Trim() : m.UserName,
                m.JoinDate,
                solved.GetValueOrDefault(m.StudentId)))
            .ToList();
    }

    public async Task<AddStudentsToGroupResponseDto> AddStudentsAsync(int groupId, AddStudentsToGroupDto dto)
    {
        bool groupExists = await db.Groups.AnyAsync(g => g.Id == groupId);
        if (!groupExists)
            throw new AppException($"Group with ID {groupId} not found", StatusCodes.Status404NotFound);

        await EnsureCanManageGroupAsync(groupId);
        await EnsureGroupIsActiveAsync(groupId);

        var existingStudentIds = await db.GroupStudents
            .Where(gs => gs.GroupId == groupId)
            .Select(gs => gs.StudentId)
            .ToListAsync();

        var alreadyInGroup = dto.StudentIds
            .Intersect(existingStudentIds)
            .ToList();

        var newStudentIds = dto.StudentIds
            .Except(existingStudentIds)
            .ToList();

        await using var transaction = await db.Database.BeginTransactionAsync();
        var affectedUserIds = await db.Students
            .Where(s => newStudentIds.Contains(s.Id))
            .Select(s => s.UserId)
            .ToListAsync();
        foreach (var userId in affectedUserIds.Distinct().Order())
            await AccountTokenService.LockAccountAsync(db, userId);
        await media.LockAccountWritesAsync(affectedUserIds);

        await stats.LockGroupsAsync([groupId]);
        await EnsureGroupIsActiveAsync(groupId);
        var joinedMeanwhile = await db.GroupStudents
            .Where(gs => gs.GroupId == groupId && newStudentIds.Contains(gs.StudentId))
            .Select(gs => gs.StudentId)
            .ToListAsync();
        if (joinedMeanwhile.Count > 0)
        {
            alreadyInGroup = alreadyInGroup.Union(joinedMeanwhile).ToList();
            newStudentIds = newStudentIds.Except(joinedMeanwhile).ToList();
        }

        var students = await db.Students
            .Where(s => newStudentIds.Contains(s.Id) && s.User.RoleID == MIO.Core.Enums.Role.Student)
            .ToListAsync();

        var missingIds = newStudentIds
            .Except(students.Select(s => s.Id))
            .ToList();

        var notAccepted = students.Where(s => !s.IsAccepted).Select(s => s.Id).Order().ToList();
        if (notAccepted.Count > 0)
            throw new AppException(
                "STUDENT_NOT_ACCEPTED",
                $"Students who are awaiting approval cannot be added to a group: {string.Join(", ", notAccepted)}.",
                StatusCodes.Status400BadRequest);

        var studentUserIds = students.Select(s => s.UserId).ToList();
        var inactiveUserIds = await db.Users
            .Where(u => studentUserIds.Contains(u.Id) && !u.IsActive)
            .Select(u => u.Id)
            .ToListAsync();
        var deactivated = students.Where(s => inactiveUserIds.Contains(s.UserId)).Select(s => s.Id).Order().ToList();
        if (deactivated.Count > 0)
            throw new AppException(
                "STUDENT_DEACTIVATED",
                $"Deactivated students cannot be added to a group until they are reactivated: {string.Join(", ", deactivated)}.",
                StatusCodes.Status400BadRequest);

        var joinDate = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var groupStudents = students.Select(s => new GroupStudent
        {
            GroupId = groupId,
            StudentId = s.Id,
            JoinDate = joinDate
        });

        db.GroupStudents.AddRange(groupStudents);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        return new AddStudentsToGroupResponseDto(
            Message: $"{students.Count} students added successfully",
            AlreadyInGroup: alreadyInGroup,
            MissingIds: missingIds
        );
    }

    public async Task<bool> RemoveStudentAsync(int groupId, int studentId)
    {
        await EnsureCanManageGroupAsync(groupId);
        await EnsureGroupIsActiveAsync(groupId);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await contestAccess.AcquireParticipationLockAsync(studentId, exclusive: true);

        var entry = await db.GroupStudents
            .FirstOrDefaultAsync(gs => gs.GroupId == groupId && gs.StudentId == studentId);

        if (entry is null)
            throw new AppException($"Student {studentId} is not in group {groupId}", StatusCodes.Status404NotFound);

        db.GroupStudents.Remove(entry);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return true;
    }

    public async Task<IEnumerable<GroupContestDto>> GetContestsAsync(int groupId)
    {
        bool groupExists = await db.Groups.AnyAsync(g => g.Id == groupId);
        if (!groupExists)
            throw new AppException($"Group with ID {groupId} not found", StatusCodes.Status404NotFound);

        await EnsureCanViewGroupAsync(groupId);

        var contests = await db.GroupContests
            .Where(gc => gc.GroupId == groupId && !gc.Contest.IsDeleted)
            .Select(gc => new GroupContestDto(
                gc.ContestId,
                gc.Contest.Title,
                gc.AddDate,
                gc.Contest.StartAt,
                gc.Contest.EndAt,
                0,
                gc.Contest.Status,
                gc.Contest.CancelledAt
            ))
            .ToListAsync();

        return await WithParticipantCounts(contests);
    }

    public async Task<bool> AddContestAsync(int groupId, int contestId)
    {
        bool groupExists = await db.Groups.AnyAsync(g => g.Id == groupId);
        if (!groupExists)
            throw new AppException($"Group with ID {groupId} not found", StatusCodes.Status404NotFound);

        await EnsureCanManageGroupAsync(groupId);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await stats.LockContestAsync(contestId, exclusive: true);
        await stats.LockGroupsAsync([groupId]);

        await EnsureGroupIsActiveAsync(groupId);

        bool contestExists = await db.Contests.AnyAsync(c => c.Id == contestId && !c.IsDeleted);
        if (!contestExists)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        await EnsureContestGroupCanChangeAsync(contestId);

        bool alreadyIn = await db.GroupContests
            .AnyAsync(gc => gc.GroupId == groupId && gc.ContestId == contestId);
        if (alreadyIn)
            throw new AppException($"Contest {contestId} is already in group {groupId}", StatusCodes.Status409Conflict);

        bool inAnotherGroup = await db.GroupContests
            .AnyAsync(gc => gc.ContestId == contestId && gc.GroupId != groupId);
        if (inAnotherGroup)
            throw new AppException($"Contest {contestId} already belongs to another group", StatusCodes.Status409Conflict);

        db.GroupContests.Add(new GroupContest { GroupId = groupId, ContestId = contestId, AddDate = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime) });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return true;
    }

    public async Task<bool> RemoveContestAsync(int groupId, int contestId)
    {
        await EnsureCanManageGroupAsync(groupId);

        var entry = await db.GroupContests
            .FirstOrDefaultAsync(gc => gc.GroupId == groupId && gc.ContestId == contestId);

        if (entry is null)
            throw new AppException($"Contest {contestId} is not in group {groupId}", StatusCodes.Status404NotFound);

        await EnsureContestGroupCanChangeAsync(contestId);

        throw new AppException(
            "CONTEST_GROUP_REQUIRED",
            "A contest cannot be removed from its group. Move it to another group by editing the contest, or archive it.",
            StatusCodes.Status409Conflict);
    }

    public async Task<IEnumerable<GroupContestDto>> GetContestsForStudentAsync(int studentId)
    {
        var studentUserId = await db.Students.Where(s => s.Id == studentId).Select(s => (int?)s.UserId).FirstOrDefaultAsync();
        if (studentUserId is null)
            throw new AppException($"Student with ID {studentId} not found", StatusCodes.Status404NotFound);

        int? onlyGroupsOfTrainer = null;
        if (currentUser.Role == "Student")
        {
            if (studentUserId != currentUser.UserId)
                throw new AppException("You are not authorized to view this student's contests", StatusCodes.Status403Forbidden);
        }
        else if (currentUser.Role != "Admin")
        {
            onlyGroupsOfTrainer = await CurrentTrainerIdAsync();
            var leadsTheirGroup = onlyGroupsOfTrainer != null && await db.GroupStudents
                .AnyAsync(gs => gs.StudentId == studentId && gs.Group.TrainerId == onlyGroupsOfTrainer);
            if (!leadsTheirGroup)
                throw new AppException("You are not authorized to view this student's contests", StatusCodes.Status403Forbidden);
        }

        var contests = await db.GroupStudents
            .Where(gs => gs.StudentId == studentId)
            .Where(gs => onlyGroupsOfTrainer == null || gs.Group.TrainerId == onlyGroupsOfTrainer)
            .SelectMany(gs => gs.Group.GroupContests)
            .Where(gc => !gc.Contest.IsDeleted)
            .Select(gc => new GroupContestDto(
                gc.ContestId,
                gc.Contest.Title,
                gc.AddDate,
                gc.Contest.StartAt,
                gc.Contest.EndAt,
                0,
                gc.Contest.Status,
                gc.Contest.CancelledAt
            ))
            .Distinct()
            .ToListAsync();

        return await WithParticipantCounts(contests);
    }

    private async Task<List<GroupContestDto>> WithParticipantCounts(List<GroupContestDto> contests)
    {
        var counts = await db.CountByContestAsync(contests.Select(c => c.ContestId).Distinct().ToList());
        var now = time.GetUtcNow().UtcDateTime;
        return contests
            .Select(c => c with
            {
                ParticipantCount = counts.GetValueOrDefault(c.ContestId),
                Status = ContestLifecycle.GetStatus(c.Status, c.StartAt, c.EndAt, now),
            })
            .ToList();
    }

    public async Task<IEnumerable<GroupResponseDto>> GetGroupsForStudentByUserIdAsync(int userId)
    {
        var studentId = await db.Students
            .Where(s => s.UserId == userId)
            .Select(s => (int?)s.Id)
            .FirstOrDefaultAsync();

        if (studentId is null)
            return [];

        var showTrainerEmail = ShowTrainerEmail;

        return await db.GroupStudents
            .Where(gs => gs.StudentId == studentId && !gs.Group.IsArchived)
            .Select(gs => gs.Group)
            .Select(g => new GroupResponseDto(
                g.Id, g.Name, g.Description, g.StartDate, g.TrainerId ?? 0, g.GroupStudents.Count,
                g.Trainer != null ? ((g.Trainer.User.FirstName + " " + g.Trainer.User.LastName).Trim()) : null,
                g.Trainer != null && showTrainerEmail ? g.Trainer.User.Email : null,
                g.Trainer != null ? g.Trainer.Specialization : null,
                g.IsArchived, g.ArchivedAt))
            .ToListAsync();
    }

    private async Task EnsureContestGroupCanChangeAsync(int contestId)
    {
        var contest = await db.Contests
            .Where(c => c.Id == contestId)
            .Select(c => new { c.Status, c.StartAt, c.EndAt })
            .FirstOrDefaultAsync();
        if (contest is null) return;

        switch (ContestLifecycle.GetStatus(contest.Status, contest.StartAt, contest.EndAt, time.GetUtcNow().UtcDateTime))
        {
            case MIO.Core.Enums.ContestStatus.Cancelled:
                throw new AppException(
                    "CONTEST_CANCELLED",
                    "This contest was cancelled. It cannot be changed or reactivated.",
                    StatusCodes.Status409Conflict);
            case MIO.Core.Enums.ContestStatus.Ended:
                throw new AppException(
                    "CONTEST_ENDED",
                    "This contest has ended and can no longer be edited.",
                    StatusCodes.Status403Forbidden);
            case MIO.Core.Enums.ContestStatus.Running:
                throw new AppException(
                    "CONTEST_RUNNING",
                    "The group of a running contest cannot be changed.",
                    StatusCodes.Status409Conflict);
        }
    }

    private Task<int?> CurrentTrainerIdAsync() =>
        db.Trainers
            .Where(t => t.UserId == currentUser.UserId)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

    private async Task EnsureCanManageGroupAsync(int groupId)
    {
        if (currentUser.Role == "Admin") return;

        var groupTrainerId = await db.Groups
            .Where(g => g.Id == groupId)
            .Select(g => g.TrainerId)
            .FirstOrDefaultAsync();

        var myTrainerId = await CurrentTrainerIdAsync();

        if (myTrainerId == null || groupTrainerId == null || groupTrainerId != myTrainerId)
            throw new AppException("You are not authorized to manage this group", StatusCodes.Status403Forbidden);
    }

    private async Task EnsureCanViewGroupAsync(int groupId)
    {
        if (currentUser.Role == "Admin") return;

        if (currentUser.Role == "Trainer")
        {
            var groupTrainerId = await db.Groups
                .Where(g => g.Id == groupId)
                .Select(g => g.TrainerId)
                .FirstOrDefaultAsync();
            var myTrainerId = await CurrentTrainerIdAsync();

            if (myTrainerId != null && groupTrainerId == myTrainerId) return;
            throw new AppException("You are not authorized to view this group", StatusCodes.Status403Forbidden);
        }

        var isMember = await db.GroupStudents
            .AnyAsync(gs => gs.GroupId == groupId && gs.Student.UserId == currentUser.UserId);
        if (!isMember)
            throw new AppException("You are not authorized to view this group", StatusCodes.Status403Forbidden);
    }
}