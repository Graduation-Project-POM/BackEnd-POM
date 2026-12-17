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
    // OD-48: students never receive their trainer's e-mail address.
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
            // A trainer may only see the groups they own. A user with the Trainer
            // role but no Trainer profile owns nothing — return an empty list
            // rather than leaking unowned (TrainerId == null) groups.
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
            // Only the profile of an account that is a trainer now can be given a group.
            bool trainerExists = await db.Trainers.AnyAsync(t => t.Id == dto.TrainerId && t.User.RoleID == MIO.Core.Enums.Role.Trainer);
            if (!trainerExists)
                throw new AppException($"Trainer with ID {dto.TrainerId} not found", StatusCodes.Status404NotFound);
            trainerId = dto.TrainerId;
        }

        // Joins the caller's transaction when there is one (an idempotent request commits the operation together with its record).
        await using var transaction = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        if (trainerId is int owner)
            await LockTrainerAccountAsync(owner);

        var group = new Group
        {
            Name = dto.Name,
            Description = dto.Description,
            TrainerId = trainerId,
            // BUG-20: dates are UTC dates taken from the injected clock.
            StartDate = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime)
        };

        db.Groups.Add(group);
        await db.SaveChangesAsync();
        if (transaction != null) await transaction.CommitAsync();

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

    /// <summary>
    /// OD-15, trainer side (owner decision 2026-12-09): an owned group is protected history of
    /// the trainer's account, so giving a group to a trainer is serialized with that account's
    /// deletion — the same account lock and per-account write lock, in the same order. The
    /// trainer is read again under the locks: one deleted meanwhile is reported as not found
    /// (404) instead of failing the insert, and a deactivated one is refused with 409
    /// ACCOUNT_INACTIVE. Requires the caller's transaction.
    /// </summary>
    private async Task LockTrainerAccountAsync(int trainerId)
    {
        var userId = await db.Trainers.Where(t => t.Id == trainerId).Select(t => (int?)t.UserId).FirstOrDefaultAsync();
        if (userId is int id)
        {
            await AccountTokenService.LockAccountAsync(db, id);
            await media.LockAccountWritesAsync([id]);
        }
        var trainer = userId == null ? null : await db.Trainers
            .Where(t => t.Id == trainerId && t.User.RoleID == MIO.Core.Enums.Role.Trainer)
            .Select(t => new { t.User.IsActive })
            .FirstOrDefaultAsync();
        if (trainer == null)
            throw new AppException($"Trainer with ID {trainerId} not found", StatusCodes.Status404NotFound);

        // Only an active trainer can be given a group (Phase 8). Read under the account lock,
        // which deactivation also takes, so a deactivation cannot slip in before the commit.
        if (!trainer.IsActive)
            throw new AppException(AccountAccess.Inactive,
                $"Trainer with ID {trainerId} is deactivated. Reactivate the account or choose an active trainer.",
                StatusCodes.Status409Conflict);
    }

    public async Task<bool> DeleteAsync(int id)
    {
        var group = await db.Groups.FindAsync(id);
        if (group is null)
            throw new AppException($"Group with ID {id} not found", StatusCodes.Status404NotFound);

        await EnsureCanManageGroupAsync(id);

        // Deleting a group archives (soft-deletes) the contests assigned to it, so
        // they disappear from every list while their submissions, grades and
        // participants stay linked to them. The GroupContest links go with the group.
        var contests = await db.Contests
            .Where(c => !c.IsDeleted && db.GroupContests.Any(gc => gc.GroupId == id && gc.ContestId == c.Id))
            .ToListAsync();

        var now = time.GetUtcNow().UtcDateTime;

        // OD-46: a group whose contests have history is never deleted. "History" is any
        // contest of the group, archived or not, that has ended, or that was cancelled
        // after its start (or at an unknown time). A running one is reported by the more
        // specific message below.
        var hasHistory = await db.Contests.AnyAsync(c =>
            db.GroupContests.Any(gc => gc.GroupId == id && gc.ContestId == c.Id) &&
            ((c.Status != MIO.Core.Enums.ContestStatus.Cancelled && c.EndAt <= now) ||
             (c.Status == MIO.Core.Enums.ContestStatus.Cancelled && (c.CancelledAt == null || c.CancelledAt >= c.StartAt))));

        // Deleting the group would archive its contests; a running contest cannot be
        // archived (it has to be cancelled first), so the group cannot be deleted either.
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

    /// <summary>
    /// Archives a group (OD-46): everything is kept — the group, its members, its trainer,
    /// its contests and their results — and none of its contests is archived with it.
    /// Refused while a contest of the group is running, and while it still has an upcoming
    /// contest (that contest has to be moved or archived first).
    /// </summary>
    public async Task<bool> ArchiveAsync(int id)
    {
        var group = await db.Groups.FindAsync(id);
        if (group is null)
            throw new AppException($"Group with ID {id} not found", StatusCodes.Status404NotFound);

        await EnsureCanManageGroupAsync(id);

        if (group.IsArchived)
            return true;

        // BUG-09 R3: archiving is serialized with adding contests and members to this group
        // (the group lock); its state and open contests are read again under the lock.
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

    // ── Students ──────────────────────────────────────────────

    public async Task<IEnumerable<GroupStudentDto>> GetStudentsAsync(int groupId)
    {
        bool groupExists = await db.Groups.AnyAsync(g => g.Id == groupId);
        if (!groupExists)
            throw new AppException($"Group with ID {groupId} not found", StatusCodes.Status404NotFound);

        await EnsureCanViewGroupAsync(groupId);

        // P6-D08: a member's group-scoped solved count — distinct problems they submitted to
        // in the contests currently assigned to this group, cancelled contests excluded and
        // archived ones included. Never the member's global statistics.
        var solved = await stats.GroupSolvedAsync(groupId);

        var members = await db.GroupStudents
            .Where(gs => gs.GroupId == groupId)
            .Select(gs => new { gs.StudentId, gs.Student.User.UserName, gs.Student.User.FirstName, gs.Student.User.LastName, gs.JoinDate })
            .ToListAsync();

        // 7-D13 (BUG-12): FullName is the real name only for an administrator and for the trainer
        // of this group (EnsureCanViewGroupAsync admitted no other trainer). A student member sees
        // classmates by username, as before: real names of peers are never shown to students.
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

        // OD-15: a membership is protected history, so adding one is serialized with the
        // deletion of each student's account (the same per-account write lock, ascending order).
        // Students are read again under the locks: an account deleted meanwhile is reported as
        // missing instead of failing the insert.
        await using var transaction = await db.Database.BeginTransactionAsync();
        var affectedUserIds = await db.Students
            .Where(s => newStudentIds.Contains(s.Id))
            .Select(s => s.UserId)
            .ToListAsync();
        // OD-42: the account lock is the one deactivation, reactivation and deletion take, so a
        // student's status cannot change between the check below and the insert. All account
        // locks first, then all upload locks, each in ascending id order — the same order as
        // account deletion (account, then uploads), so the two cannot deadlock.
        foreach (var userId in affectedUserIds.Distinct().Order())
            await AccountTokenService.LockAccountAsync(db, userId);
        await media.LockAccountWritesAsync(affectedUserIds);

        // BUG-09 R2: one writer per group (after the account and upload locks, as in the global
        // order). The group's archived state and its current members are read again under the
        // lock, so a simultaneous request for the same student reports it as already in the
        // group instead of failing on the unique index, and nobody joins a group being archived.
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

        // Only profiles of accounts that are students now. A profile left over from an
        // earlier role (the account is a trainer or admin today) is not a student.
        var students = await db.Students
            .Where(s => newStudentIds.Contains(s.Id) && s.User.RoleID == MIO.Core.Enums.Role.Student)
            .ToListAsync();

        var missingIds = newStudentIds
            .Except(students.Select(s => s.Id))
            .ToList();

        // Only accepted students can join a group. If any requested student is still
        // awaiting approval the whole request is refused and nobody is added.
        var notAccepted = students.Where(s => !s.IsAccepted).Select(s => s.Id).Order().ToList();
        if (notAccepted.Count > 0)
            throw new AppException(
                "STUDENT_NOT_ACCEPTED",
                $"Students who are awaiting approval cannot be added to a group: {string.Join(", ", notAccepted)}.",
                StatusCodes.Status400BadRequest);

        // OD-42: a deactivated account cannot join a new group until it is reactivated. Existing
        // memberships and their history are not touched. All-or-nothing, like the rule above.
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

        var joinDate = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);   // UTC date (BUG-20)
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
        // The roster of an archived group is part of its history.
        await EnsureGroupIsActiveAsync(groupId);

        // Removal ends the student's participation in the group's contests at once. It
        // waits for any submission of that student that is being written right now, and
        // every submission after it sees the removal. Nothing else is touched: earlier
        // submissions, grades and feedback stay exactly as they are.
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

    // ── Contests ──────────────────────────────────────────────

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

        // BUG-09 R3: one transaction under the contest lock (exclusive) and then the group lock
        // (global order: contest lifecycle → group). Everything below is read under both locks,
        // so two requests can neither link the same contest twice nor put it into two groups,
        // and a cancellation, a move or the group's archival cannot slip in between.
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

        // A contest always belongs to a group: its group decides who takes part and who
        // grades. The link is never removed on its own. An upcoming contest is moved to
        // another group by editing the contest (PUT /Contest/{id} with groupId), which
        // replaces the link in one step.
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

        // Admin: any student. Student: only themself. Trainer: only what happens in the
        // groups they lead, and only for a student who is in one of them (OD-44).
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

        // A user with no student profile simply belongs to no groups.
        if (studentId is null)
            return [];

        var showTrainerEmail = ShowTrainerEmail;

        // A student's group list shows active groups only. Their contests in an archived
        // group stay reachable through the contest pages.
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

    /// <summary>
    /// The group of a contest decides who takes part in it, so the link can only be
    /// added or removed while the contest is upcoming — the same rule as editing it.
    /// </summary>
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