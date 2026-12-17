using MIO.Core.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Settings;
using MIO.Core.DTOs.ContestDTOs;
using MIO.Core.DTOs.ProblemDTOs;
using MIO.Core.Entities;
using MIO.Core.Interfaces;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Core.Entities;

namespace MIO.Infrastructure.Services;

public class ContestService:IContestService
{
    private readonly AppDbContext _dbContext;
    private readonly ICurrentUserService _currentUser;

    private readonly TimeProvider _time;
    private readonly ContestAccessService _access;
    private readonly StudentStatistics _stats;

    public ContestService(AppDbContext dbContext,ICurrentUserService currentUserService, TimeProvider timeProvider,
                          ContestAccessService access, StudentStatistics stats)
    {
        _stats = stats;
        _dbContext=dbContext;
        _currentUser=currentUserService;
        _time = timeProvider;
        _access = access;
    }
 
    
    public async Task<Contest> CreateContest(createContestDTO createContestDTO)
    {
        var isAdmin = _currentUser.Role == "Admin";

        var trainerId = await _dbContext.Trainers
            .Where(t => t.UserId == _currentUser.UserId)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

        // Trainers own the contests they create; admins may also create (no owner).
        if (trainerId == null && !isAdmin)
        {
            throw new AppException($"You must be a Trainer to create a contest", StatusCodes.Status403Forbidden);
        }

        // A contest must be assigned to a group on creation.
        if (createContestDTO.GroupId <= 0)
            throw new AppException("GROUP_REQUIRED", "A contest must be assigned to a group.", StatusCodes.Status400BadRequest);

        // BUG-09 R3: the group is read and the contest linked under the group lock, so a
        // simultaneous archival of the group cannot leave an archived group with a new contest.
        // Joins the caller's transaction when there is one (an idempotent request commits the operation together with its record).
        await using var transaction = _dbContext.Database.CurrentTransaction == null ? await _dbContext.Database.BeginTransactionAsync() : null;
        await _stats.LockGroupsAsync([createContestDTO.GroupId]);

        var group = await _dbContext.Groups
            .FirstOrDefaultAsync(g => g.Id == createContestDTO.GroupId);
        if (group == null)
            throw new AppException($"Group with ID {createContestDTO.GroupId} not found", StatusCodes.Status404NotFound);

        if (group.IsArchived)
            throw new AppException("GROUP_ARCHIVED", "This group is archived and can no longer be changed.", StatusCodes.Status409Conflict);

        // Role-based enforcement: a trainer may only assign a contest to a group
        // they own. Admins may assign to any group.
        if (!isAdmin && group.TrainerId != trainerId)
            throw new AppException("You can only assign contests to your own groups.", StatusCodes.Status403Forbidden);

        var startAt = createContestDTO.StartAt ?? default;
        var endAt = createContestDTO.EndAt ?? default;
        EnsureValidDates(startAt, endAt);

        // Unknown, deleted or (for a trainer) unavailable problems are rejected, not ignored.
        var problems = await ResolveAttachableProblemsAsync(createContestDTO.ProblemIds, [], isAdmin, trainerId);

        var contest = new Contest
        {
            Title = createContestDTO.Title,
            Description = createContestDTO.Description,
            TrainerId = trainerId,
            // The state is derived from the dates; a client-supplied status is ignored.
            Status = ContestStatus.Upcoming,
            Difficulty = createContestDTO.Difficulty,
            Problems = problems,
            StartAt = startAt,
            EndAt = endAt
        };

        // Create the contest and link it to the group in one transaction so the
        // contest always appears inside its assigned group.
        _dbContext.Contests.Add(contest);
        _dbContext.GroupContests.Add(new GroupContest { Group = group, Contest = contest, AddDate = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) });
        await _dbContext.SaveChangesAsync();
        if (transaction != null) await transaction.CommitAsync();
        return contest;

    }
    

    /// <summary>
    /// Direct enrollment is retired: taking part in a contest comes only from membership
    /// of a group the contest is assigned to. Existing enrollment rows are kept as history
    /// and grant nothing; no new ones are created.
    /// </summary>
    public Task<AddStudentsToContestResponseDTO> AddStudentToContest(int contestId, AddStudentsToContestDTO dto) =>
        throw new AppException(
            "DIRECT_ENROLLMENT_RETIRED",
            "Students can no longer be enrolled in a contest directly. Add them to the contest's group instead.",
            StatusCodes.Status410Gone);


    public async Task<List<ContestDTO>> GetContests()
    {
        var isAdmin = _currentUser.Role == "Admin";

        var trainerId = await _dbContext.Trainers
            .Where(t => t.UserId == _currentUser.UserId)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

        var query = _dbContext.Contests.Where(c => !c.IsDeleted);

        // A trainer sees only contests that belong to a group they own
        // (linked via GroupContest → Group.TrainerId). Admins see all contests.
        if (!isAdmin)
            query = query.Where(c => _dbContext.GroupContests
                .Any(gc => gc.ContestId == c.Id && gc.Group.TrainerId == trainerId));

        var contests = await query
            .Select(c => new ContestDTO
            {
                Id = c.Id,
                Title = c.Title,
                Description = c.Description,
                Status = c.Status,
                Difficulty = c.Difficulty,
                StartAt = c.StartAt,
                EndAt = c.EndAt,
                CancelledAt = c.CancelledAt,
                TrainerId = c.TrainerId ?? 0,
                ProblemCount = c.Problems.Count(p => !p.IsDeleted),
                GroupId = _dbContext.GroupContests
                    .Where(gc => gc.ContestId == c.Id)
                    .Select(gc => (int?)gc.GroupId)
                    .FirstOrDefault(),
                GroupName = _dbContext.GroupContests
                    .Where(gc => gc.ContestId == c.Id)
                    .Select(gc => gc.Group.Name)
                    .FirstOrDefault()
            })
            .ToListAsync();

        var counts = await _dbContext.CountByContestAsync(contests.Select(c => c.Id).ToList());
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var contest in contests)
        {
            contest.StudentCount = counts.GetValueOrDefault(contest.Id);
            contest.Status = ContestLifecycle.GetStatus(contest.Status, contest.StartAt, contest.EndAt, now);
        }
        return contests;
    }

    public async Task<ContestDTO> GetContestById(int contestId)
    {
        var contest = await _dbContext.Contests
            .Where(c => c.Id == contestId && !c.IsDeleted)
            .Select(c => new ContestDTO
            {
                Id = c.Id,
                Title = c.Title,
                Description = c.Description,
                Status = c.Status,
                Difficulty = c.Difficulty,
                StartAt = c.StartAt,
                EndAt = c.EndAt,
                CancelledAt = c.CancelledAt,
                TrainerId = c.TrainerId ?? 0,
                ProblemCount = c.Problems.Count(p => !p.IsDeleted),
                GroupId = _dbContext.GroupContests
                    .Where(gc => gc.ContestId == c.Id)
                    .Select(gc => (int?)gc.GroupId)
                    .FirstOrDefault(),
                GroupName = _dbContext.GroupContests
                    .Where(gc => gc.ContestId == c.Id)
                    .Select(gc => gc.Group.Name)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync();

        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        contest.StudentCount = await _dbContext.CountForContestAsync(contestId);
        contest.Status = ContestLifecycle.GetStatus(
            contest.Status, contest.StartAt, contest.EndAt, _time.GetUtcNow().UtcDateTime);
        return contest;
    }


    /// <summary>
    /// P6-D07: one row per actual participant (a student with a submission in the contest)
    /// and per legacy enrollment row. ProblemSolved and Score are always computed from the
    /// contest's own submissions — the legacy ContestStudents counters are kept in the
    /// database but are never returned as results. A legacy row without a submission is
    /// listed with zero values and IsParticipant = false; it makes nobody a participant.
    /// The values are the contest's own historical results, so a cancelled contest still
    /// shows them here (they do not count in any global statistic).
    /// </summary>
    public async Task<ContestsStudentsResponseDTO> GetContestsStudents(int contestId)
    {
        if (!await _dbContext.Contests.AnyAsync(c => c.Id == contestId && !c.IsDeleted))
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        var results = await ContestResultsAsync(contestId);

        var legacy = await _dbContext.ContestStudents
            .Where(cs => cs.ContestId == contestId)
            .Select(cs => new { cs.Id, cs.StudentId, cs.TimeToFinishTheContest })
            .ToListAsync();
        var legacyByStudent = legacy.GroupBy(l => l.StudentId).ToDictionary(g => g.Key, g => g.First());

        var studentIds = results.Keys.Union(legacyByStudent.Keys).ToList();
        var names = await _dbContext.Students
            .Where(s => studentIds.Contains(s.Id))
            .Select(s => new { s.Id, Name = s.User.FirstName + " " + s.User.LastName })
            .ToDictionaryAsync(s => s.Id, s => s.Name);

        return new ContestsStudentsResponseDTO
        {
            ContestStudents = studentIds
                .Select(id =>
                {
                    legacyByStudent.TryGetValue(id, out var row);
                    var participated = results.TryGetValue(id, out var r);
                    return new ContestStudentDto
                    {
                        Id = row?.Id ?? 0,
                        StudentId = id,
                        StudentName = names.GetValueOrDefault(id, string.Empty),
                        ContestId = contestId,
                        ProblemSolved = participated ? r.Solved : 0,
                        Score = participated ? r.Points : 0,
                        TimeToFinishTheContest = row?.TimeToFinishTheContest ?? 0,
                        IsParticipant = participated,
                    };
                })
                .OrderByDescending(x => x.IsParticipant)
                .ThenBy(x => x.StudentId)
                .ToList()
        };
    }

    /// <summary>
    /// Each participant's result in one contest, from its own submissions: distinct problems
    /// submitted and the sum of their grades. Every submission of the contest counts, also to
    /// a problem removed from the contest later (P6-D10). One grouped query.
    /// </summary>
    private async Task<Dictionary<int, (int Solved, int Points)>> ContestResultsAsync(int contestId) =>
        (await _dbContext.ProblemStudents
            .Where(ps => ps.ContestId == contestId)
            .GroupBy(ps => ps.StudentId)
            .Select(g => new
            {
                StudentId = g.Key,
                Solved = g.Select(ps => ps.ProblemId).Distinct().Count(),
                Points = g.Sum(ps => ps.Score) ?? 0
            })
            .ToListAsync())
        .ToDictionary(x => x.StudentId, x => (x.Solved, x.Points));
    
    
    public async Task<List<ProblemResponseDTO>> GetContestProblems(int contestId)
    {
        var exists = await _dbContext.Contests.AnyAsync(c => c.Id == contestId && !c.IsDeleted);
        if (!exists)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        // Only an admin or the trainer who created a problem may edit it; other
        // trainers who can see the contest get read-only access.
        var isAdmin = _currentUser.Role == "Admin";
        int? myTrainerId = null;
        if (_currentUser.Role == "Trainer")
        {
            myTrainerId = await _dbContext.Trainers
                .Where(t => t.UserId == _currentUser.UserId)
                .Select(t => (int?)t.Id)
                .FirstOrDefaultAsync();
        }

        return await _dbContext.Contests
            .Where(c => c.Id == contestId)
            .SelectMany(c => c.Problems.Where(p => !p.IsDeleted))
            .Select(p => new ProblemResponseDTO
            {
                ID = p.ID,
                CanModify = isAdmin || (myTrainerId != null && p.TrainerID == myTrainerId),
                Title = p.Title,
                Difficulty = p.Difficulty,
                Topic = p.Topic,
                PhotoUrl = p.PhotoFileKey,
                IsPublished = p.IsPublished,
                Points = p.Points,
                SolvedCount = p.SolvedCount
            })
            .ToListAsync();
    }


    public async Task<List<StudentContestProblemDto>> GetContestProblemsForStudent(int contestId)
    {
        var studentId = await _dbContext.Students
            .Where(s => s.UserId == _currentUser.UserId)
            .Select(s => (int?)s.Id)
            .FirstOrDefaultAsync();

        if (studentId == null)
            throw new AppException("Student not found for current user", StatusCodes.Status404NotFound);

        var contestExists = await _dbContext.Contests.AnyAsync(c => c.Id == contestId && !c.IsDeleted);
        if (!contestExists)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        // Two different entitlements:
        //  - eligible now (member of the contest's group): the whole contest;
        //  - not eligible any more, but took part earlier: only their own history, i.e.
        //    the problems they submitted to, with their own submission, grade and feedback.
        var eligible = await _access.IsEligibleAsync(contestId, studentId.Value);
        var ownHistoryOnly = !eligible && await _access.HasParticipatedAsync(contestId, studentId.Value);
        if (!eligible && !ownHistoryOnly)
            throw new AppException("You are not enrolled in a group for this contest", StatusCodes.Status403Forbidden);

        // Statements become visible to students when the contest starts (UTC, start
        // inclusive) and stay available afterwards. Before that nothing is returned.
        // A contest cancelled before it started never shows its statements; one cancelled
        // after it started stays available for review. A cancelled contest without a
        // recorded cancellation time is treated conservatively (not shown).
        var timing = await _dbContext.Contests
            .Where(c => c.Id == contestId)
            .Select(c => new { c.Status, c.StartAt, c.CancelledAt })
            .FirstAsync();
        if (!ContestLifecycle.StatementsVisibleToStudents(
                timing.Status, timing.StartAt, timing.CancelledAt, _time.GetUtcNow().UtcDateTime))
            return new List<StudentContestProblemDto>();

        var problems = await _dbContext.Contests
            .Where(c => c.Id == contestId)
            .SelectMany(c => c.Problems.Where(p => !p.IsDeleted))
            .Select(p => new { p.ID, p.Title, p.Statement, p.Constraints, p.Examples, p.Difficulty, p.Topic, p.PhotoFileKey, p.Points, p.SolvedCount })
            .ToListAsync();

        var problemIds = problems.Select(p => p.ID).ToList();
        // Only this contest's submissions: the same problem may also appear in other contests.
        var subs = await _dbContext.ProblemStudents
            .Where(ps => ps.ContestId == contestId && ps.StudentId == studentId && problemIds.Contains(ps.ProblemId))
            .ToListAsync();
        var subByProblem = subs.ToDictionary(s => s.ProblemId);

        if (ownHistoryOnly)
            problems = problems.Where(p => subByProblem.ContainsKey(p.ID)).ToList();

        return problems.Select(p =>
        {
            subByProblem.TryGetValue(p.ID, out var s);
            return new StudentContestProblemDto
            {
                ProblemId = p.ID,
                Title = p.Title,
                Statement = p.Statement,
                Constraints = p.Constraints,
                Examples = ProblemService.DeserializeExamples(p.Examples),
                Difficulty = p.Difficulty,
                Topic = p.Topic,
                PhotoUrl = string.IsNullOrEmpty(p.PhotoFileKey) ? null : p.PhotoFileKey,
                Submitted = s != null,
                SubmissionId = s?.Id,
                SolutionText = s?.SubmittedSolutionText,
                SolutionPhotoUrl = s?.SubmittedSolutionPhotoKey,
                SubmittedAt = s?.SubmittedAt,
                Score = s?.Score,
                Feedback = s?.Feedback,
                GradedAt = s?.GradedAt,
                Points = p.Points,
                SolvedCount = p.SolvedCount,
            };
        }).ToList();
    }

    public async Task<List<ContestLeaderboardEntryDTO>> GetContestLeaderboard(int contestId)
    {
        var contest = await _dbContext.Contests
            .Where(c => c.Id == contestId && !c.IsDeleted)
            .Select(c => new { c.TrainerId, c.Status, c.StartAt, c.CancelledAt })
            .FirstOrDefaultAsync();
        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);
        var cancelled = ContestLifecycle.IsCancelled(contest.Status);

        // Who may look at the leaderboard is a question of its own: a student who is
        // eligible for the contest right now, or staff who manage it. Having taken part
        // earlier is not enough — a student removed from the group loses this view.
        if (_access.IsStudent)
        {
            var studentId = await _dbContext.Students
                .Where(s => s.UserId == _currentUser.UserId)
                .Select(s => (int?)s.Id)
                .FirstOrDefaultAsync();

            if (studentId == null || !await _access.IsEligibleAsync(contestId, studentId.Value))
                throw new AppException("You are not enrolled in a group for this contest", StatusCodes.Status403Forbidden);
        }
        else if (!await _access.CanManageAsync(contestId, contest.TrainerId))
        {
            throw new AppException("You are not authorized to view this leaderboard", StatusCodes.Status403Forbidden);
        }

        // P6-D13: a contest cancelled after its start keeps its leaderboard as a read-only
        // historical result for the same viewers. One cancelled before it started (or at an
        // unknown time) shows students nothing, like its statements.
        if (_access.IsStudent && cancelled &&
            !ContestLifecycle.WasCancelledAfterStart(contest.Status, contest.StartAt, contest.CancelledAt))
            return new List<ContestLeaderboardEntryDTO>();

        // The leaderboard lists the contest's participants: every student who submitted
        // at least one solution in it, once each. Members who never submitted are not
        // listed; a participant who was later removed from the group or deactivated is.
        // Scores come from the contest's own submissions (all of them, P6-D10) — never from
        // the legacy ContestStudents counters, and never filtered by the global ranking pool.
        var results = await ContestResultsAsync(contestId);
        if (results.Count == 0)
            return new List<ContestLeaderboardEntryDTO>();

        var participantIds = results.Keys.ToList();
        var participants = (await _dbContext.Students
                .Where(s => participantIds.Contains(s.Id))
                .Select(s => new { StudentId = s.Id, s.User.FirstName, s.User.LastName })
                .ToListAsync())
            .Select(s => new { s.StudentId, s.FirstName, s.LastName, Score = results[s.StudentId].Points })
            .ToList();

        // Ties share a rank; names (then id) only fix the order in which tied rows are shown.
        var rows = participants
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.FirstName)
            .ThenBy(x => x.LastName)
            .ThenBy(x => x.StudentId)
            .ToList();

        var leaderboard = new List<ContestLeaderboardEntryDTO>(rows.Count);
        int rank = 0;
        int? lastScore = null;
        int seen = 0;
        foreach (var r in rows)
        {
            seen++;
            // Standard "1224" ranking: ties share the higher rank.
            if (lastScore == null || r.Score != lastScore)
            {
                rank = seen;
                lastScore = r.Score;
            }

            leaderboard.Add(new ContestLeaderboardEntryDTO
            {
                Rank = rank,
                StudentId = r.StudentId,
                StudentName = $"{r.FirstName} {r.LastName}".Trim(),
                Score = r.Score,
                ContestCancelled = cancelled
            });
        }

        return leaderboard;
    }

    public async Task<ContestDTO> UpdateContest(int contestId, UpdateContestDTO dto)
    {
        var isAdmin = _currentUser.Role == "Admin";

        var trainerId = await _dbContext.Trainers
            .Where(t => t.UserId == _currentUser.UserId)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

        if (trainerId == null && !isAdmin)
            throw new AppException("You must be a Trainer to update a contest", StatusCodes.Status403Forbidden);

        // BUG-09 R4: the whole edit is one transaction under the contest lock (exclusive), the
        // same lock cancellation, linking to a group and every submission take. The contest, its
        // state, problems and group are read under the lock, so a simultaneous edit, move or
        // cancellation cannot interleave, and a failure at any point leaves nothing changed.
        await using var transaction = await _dbContext.Database.BeginTransactionAsync();
        await _stats.LockContestAsync(contestId, exclusive: true);

        var contest = await _dbContext.Contests
            .Include(c => c.Problems)
            .FirstOrDefaultAsync(c => c.Id == contestId && !c.IsDeleted);

        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        if (!isAdmin && !await CanTrainerManageContestAsync(contestId, contest.TrainerId, trainerId))
            throw new AppException("You are not authorized to update this contest", StatusCodes.Status403Forbidden);

        // Judged on the contest as stored, before this request changes anything.
        var state = ContestLifecycle.GetStatus(contest, _time.GetUtcNow().UtcDateTime);

        // Cancellation is terminal: nothing can be changed, and it cannot be undone.
        if (state == ContestStatus.Cancelled)
            throw ContestCancelled();

        // Once a contest has ended it is read-only — no field (title, description,
        // dates, problems) may be changed by anyone, including admins.
        if (state == ContestStatus.Ended)
            throw new AppException(
                "CONTEST_ENDED",
                "This contest has ended and can no longer be edited.",
                StatusCodes.Status403Forbidden);

        // The state is derived from the dates. The only state a user can set is
        // "cancelled", and that has its own action.
        if (dto.Status == ContestStatus.Cancelled)
            throw new AppException(
                "USE_CANCEL_ACTION",
                "A contest is cancelled with the cancel action, not by editing its status.",
                StatusCodes.Status400BadRequest);

        // 7-D5 (BUG-18): an omitted or null title keeps the current one; an empty or
        // whitespace-only title is refused instead of being silently ignored.
        if (dto.Title != null && string.IsNullOrWhiteSpace(dto.Title))
            throw new AppException(
                "TITLE_REQUIRED",
                "A contest title cannot be empty.",
                StatusCodes.Status400BadRequest);

        if (state == ContestStatus.Running)
        {
            await ApplyRunningContestChangesAsync(contest, dto);
            await _dbContext.SaveChangesAsync();
            await transaction.CommitAsync();
            return await BuildContestDtoAsync(contest);
        }

        // ── Upcoming: everything may still change ─────────────────────────────

        ApplyTitleAndDescription(contest, dto);

        if (dto.Difficulty.HasValue)
            contest.Difficulty = dto.Difficulty.Value;

        if (dto.StartAt.HasValue)
            contest.StartAt = dto.StartAt.Value;

        if (dto.EndAt.HasValue)
            contest.EndAt = dto.EndAt.Value;

        if (dto.StartAt.HasValue || dto.EndAt.HasValue)
            EnsureValidDates(contest.StartAt, contest.EndAt);

        // Move the contest to another group. A contest belongs to exactly one group,
        // so the old link is replaced. Participants are derived from the group's
        // members, so they follow the contest to its new group.
        if (dto.GroupId.HasValue && dto.GroupId.Value > 0)
        {
            var newGroup = await _dbContext.Groups.FirstOrDefaultAsync(g => g.Id == dto.GroupId.Value);
            if (newGroup == null)
                throw new AppException($"Group with ID {dto.GroupId.Value} not found", StatusCodes.Status404NotFound);

            if (newGroup.IsArchived && !await _dbContext.GroupContests.AnyAsync(gc => gc.ContestId == contest.Id && gc.GroupId == newGroup.Id))
                throw new AppException("GROUP_ARCHIVED", "This group is archived and can no longer be changed.", StatusCodes.Status409Conflict);

            if (!isAdmin && newGroup.TrainerId != trainerId)
                throw new AppException("You can only assign contests to your own groups.", StatusCodes.Status403Forbidden);

            var links = await _dbContext.GroupContests
                .Where(gc => gc.ContestId == contest.Id)
                .ToListAsync();

            if (links.Count != 1 || links[0].GroupId != newGroup.Id)
            {
                // BUG-09 R3/R4: a move takes the locks of the old and the new group (ascending, after
                // the contest lock) and checks the target's archived state again under them, so it
                // is serialized with that group's archival and with other links to it.
                await _stats.LockGroupsAsync(links.Select(l => l.GroupId).Append(newGroup.Id));
                if (await _dbContext.Groups.AnyAsync(g => g.Id == newGroup.Id && g.IsArchived))
                    throw new AppException("GROUP_ARCHIVED", "This group is archived and can no longer be changed.", StatusCodes.Status409Conflict);
            }

            if (links.Count != 1 || links[0].GroupId != newGroup.Id)
            {
                _dbContext.GroupContests.RemoveRange(links);
                _dbContext.GroupContests.Add(new GroupContest { GroupId = newGroup.Id, ContestId = contest.Id, AddDate = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) });
            }
        }

        List<int> removedProblemIds = [];
        if (dto.ProblemIds != null)
        {
            // Problems already in the contest stay as they are; only additions are checked.
            var alreadyAttached = contest.Problems.Select(p => p.ID).ToList();
            var problems = await ResolveAttachableProblemsAsync(dto.ProblemIds, alreadyAttached, isAdmin, trainerId);

            // Soft-deleted problems are invisible to the editor, so they never appear in
            // the requested list; keep their links so their submissions keep counting.
            var keptDeleted = contest.Problems.Where(p => p.IsDeleted).ToList();

            removedProblemIds = contest.Problems
                .Where(p => !p.IsDeleted)
                .Select(p => p.ID)
                .Except(problems.Select(p => p.ID))
                .ToList();

            contest.Problems = problems.Concat(keptDeleted).ToList();
        }

        // A change to the problem list moves no statistic (P6-D10): submissions belong to
        // their contest, and a problem removed later keeps counting. (The former per-row
        // recomputation of the legacy ContestStudents counters is gone; see PERF-03.)
        await _dbContext.SaveChangesAsync();

        // Problems created inside a contest (not bank problems) only exist for
        // that contest. Once unlinked they are unreachable from the UI but would
        // still hold their title, blocking a new problem with the same name.
        await DeleteOrphanedContestProblemsAsync(removedProblemIds);

        await transaction.CommitAsync();
        return await BuildContestDtoAsync(contest);
    }

    /// <summary>
    /// 7-D5 (BUG-18): title — omitted/null keeps it (an empty one was refused above);
    /// description — omitted/null keeps it, an explicit empty (or whitespace-only) value clears it.
    /// </summary>
    private static void ApplyTitleAndDescription(Contest contest, UpdateContestDTO dto)
    {
        if (dto.Title != null)
            contest.Title = dto.Title;

        if (dto.Description != null)
            contest.Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description;
    }

    /// <summary>
    /// While a contest is running only its title, its description and a later end time
    /// may change. A request may repeat the current values of the other fields (clients
    /// send the whole form); any real change to them is refused and nothing is saved.
    /// </summary>
    private async Task ApplyRunningContestChangesAsync(Contest contest, UpdateContestDTO dto)
    {
        var locked = new List<string>();

        if (dto.StartAt.HasValue && dto.StartAt.Value != contest.StartAt)
            locked.Add("start time");

        if (dto.EndAt.HasValue && dto.EndAt.Value < contest.EndAt)
            locked.Add("end time (it can only be extended)");

        if (dto.Difficulty.HasValue && dto.Difficulty.Value != contest.Difficulty)
            locked.Add("difficulty");

        if (dto.GroupId is > 0)
        {
            var currentGroupIds = await _dbContext.GroupContests
                .Where(gc => gc.ContestId == contest.Id)
                .Select(gc => gc.GroupId)
                .ToListAsync();
            if (currentGroupIds.Count != 1 || currentGroupIds[0] != dto.GroupId.Value)
                locked.Add("group");
        }

        if (dto.ProblemIds != null)
        {
            var current = contest.Problems.Where(p => !p.IsDeleted).Select(p => p.ID).ToHashSet();
            if (!current.SetEquals(dto.ProblemIds))
                locked.Add("problems");
        }

        if (locked.Count > 0)
            throw new AppException(
                "CONTEST_RUNNING",
                "While a contest is running only its title, description and a later end time can be changed. " +
                $"Not allowed now: {string.Join(", ", locked)}.",
                StatusCodes.Status409Conflict);

        ApplyTitleAndDescription(contest, dto);

        if (dto.EndAt.HasValue)
            contest.EndAt = dto.EndAt.Value;
    }

    /// <summary>
    /// Cancels an upcoming or running contest. Cancellation is permanent: it cannot be
    /// undone, and the contest accepts no further submissions, changes or grading.
    /// Existing submissions, grades and feedback are left untouched.
    /// </summary>
    public async Task<ContestDTO> CancelContest(int contestId)
    {
        var isAdmin = _currentUser.Role == "Admin";

        var trainerId = await _dbContext.Trainers
            .Where(t => t.UserId == _currentUser.UserId)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

        if (trainerId == null && !isAdmin)
            throw new AppException("You must be a Trainer to cancel a contest", StatusCodes.Status403Forbidden);

        var contest = await _dbContext.Contests
            .Include(c => c.Problems)
            .FirstOrDefaultAsync(c => c.Id == contestId && !c.IsDeleted);

        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        if (!isAdmin && !await CanTrainerManageContestAsync(contestId, contest.TrainerId, trainerId))
            throw new AppException("You are not authorized to cancel this contest", StatusCodes.Status403Forbidden);

        EnsureCancellable(contest);

        // P6-D03/D04 and §24: the cancellation and the removal of the contest's contribution
        // to every statistic happen in one transaction. The contest lock (exclusive) waits for
        // submissions, withdrawals and gradings in progress in this contest and keeps new ones
        // out until the cancellation is committed, after which they see it cancelled.
        await using (var transaction = await _dbContext.Database.BeginTransactionAsync())
        {
            await _stats.LockContestAsync(contestId, exclusive: true);

            // Re-read under the lock: a concurrent cancellation, archival or end may have won.
            await _dbContext.Entry(contest).ReloadAsync();
            if (_dbContext.Entry(contest).State == EntityState.Detached || contest.IsDeleted)
                throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);
            EnsureCancellable(contest);

            // Everyone and everything the contest's submissions count for — taken from the
            // submissions themselves, not from the current problem list (a submission may be
            // to a problem removed from the contest later). Stable under the contest lock.
            var studentIds = await _dbContext.ProblemStudents
                .Where(ps => ps.ContestId == contestId).Select(ps => ps.StudentId).Distinct().ToListAsync();
            var problemIds = await _dbContext.ProblemStudents
                .Where(ps => ps.ContestId == contestId).Select(ps => ps.ProblemId).Distinct().ToListAsync();
            await _stats.LockAsync(studentIds, problemIds);

            contest.Status = ContestStatus.Cancelled;
            contest.CancelledAt = _time.GetUtcNow().UtcDateTime;
            await _dbContext.SaveChangesAsync();

            // Submissions, grades and feedback stay untouched; only the counters change.
            await _stats.RecomputeAsync(studentIds, problemIds);
            await transaction.CommitAsync();
        }

        return await BuildContestDtoAsync(contest);
    }

    private void EnsureCancellable(Contest contest)
    {
        var state = ContestLifecycle.GetStatus(contest, _time.GetUtcNow().UtcDateTime);

        if (state == ContestStatus.Cancelled)
            throw ContestCancelled();

        if (state == ContestStatus.Ended)
            throw new AppException(
                "CONTEST_ENDED",
                "This contest has ended and can no longer be cancelled.",
                StatusCodes.Status403Forbidden);
    }

    private static AppException ContestCancelled() =>
        new("CONTEST_CANCELLED",
            "This contest was cancelled. It cannot be changed or reactivated.",
            StatusCodes.Status409Conflict);

    private async Task<ContestDTO> BuildContestDtoAsync(Contest contest) => new()
    {
        Id = contest.Id,
        Title = contest.Title,
        Description = contest.Description!,
        Status = ContestLifecycle.GetStatus(contest, _time.GetUtcNow().UtcDateTime),
        CancelledAt = contest.CancelledAt,
        Difficulty = contest.Difficulty,
        StartAt = contest.StartAt,
        EndAt = contest.EndAt,
        TrainerId = contest.TrainerId ?? 0,
        ProblemCount = contest.Problems.Count(p => !p.IsDeleted),
        StudentCount = await _dbContext.CountForContestAsync(contest.Id),
        GroupId = await _dbContext.GroupContests
            .Where(gc => gc.ContestId == contest.Id)
            .Select(gc => (int?)gc.GroupId)
            .FirstOrDefaultAsync(),
        GroupName = await _dbContext.GroupContests
            .Where(gc => gc.ContestId == contest.Id)
            .Select(gc => gc.Group.Name)
            .FirstOrDefaultAsync()
    };


    public async Task DeleteContest(int contestId)
    {
        var isAdmin = _currentUser.Role == "Admin";

        var trainerId = await _dbContext.Trainers
            .Where(t => t.UserId == _currentUser.UserId)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

        if (trainerId == null && !isAdmin)
            throw new AppException("You must be a Trainer to delete a contest", StatusCodes.Status403Forbidden);

        // BUG-09 R4: archival is serialized with edits, moves, cancellation and linking to a
        // group (contest lock, exclusive); the contest is read under the lock.
        await using var transaction = await _dbContext.Database.BeginTransactionAsync();
        await _stats.LockContestAsync(contestId, exclusive: true);

        var contest = await _dbContext.Contests
            .FirstOrDefaultAsync(c => c.Id == contestId && !c.IsDeleted);

        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        if (!isAdmin && !await CanTrainerManageContestAsync(contestId, contest.TrainerId, trainerId))
            throw new AppException("You are not authorized to delete this contest", StatusCodes.Status403Forbidden);

        // A running contest is stopped by cancelling it, never by archiving it. Upcoming,
        // ended and cancelled contests can be archived as before.
        if (ContestLifecycle.GetStatus(contest, _time.GetUtcNow().UtcDateTime) == ContestStatus.Running)
            throw new AppException(
                "CONTEST_RUNNING",
                "A running contest cannot be archived. If it has to be stopped, cancel it.",
                StatusCodes.Status409Conflict);

        // Archive (soft-delete) instead of removing the row: the contest disappears
        // from every list (queries exclude IsDeleted), but its submissions, grades,
        // participants and problem links stay intact and linked to it.
        contest.IsDeleted = true;
        contest.DeletedAt = _time.GetUtcNow().UtcDateTime;
        await _dbContext.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    /// <summary>
    /// Deletes contest-only problems (IsBankProblem = false) from the given ids
    /// that are no longer attached to any contest.
    /// </summary>
    private async Task DeleteOrphanedContestProblemsAsync(IReadOnlyCollection<int> problemIds)
    {
        if (problemIds.Count == 0) return;

        // p.Contests includes archived contests, so a problem still linked to one is
        // not an orphan. Problems with any submission are kept so no student work or
        // grade is ever deleted with them.
        var orphans = await _dbContext.Problems
            .Where(p => problemIds.Contains(p.ID) && !p.IsBankProblem && !p.Contests.Any() &&
                        !_dbContext.ProblemStudents.Any(ps => ps.ProblemId == p.ID) &&
                        !_dbContext.ProblemBankSubmissions.Any(b => b.ProblemId == p.ID) &&
                        // The root of a version lineage is kept for its versions.
                        !_dbContext.Problems.Any(v => v.OriginProblemId == p.ID))
            .ToListAsync();

        if (orphans.Count == 0) return;

        // Only problems without any submission are removed, so no counter can change
        // (BUG-21: the former recomputation of "affected students" here never found anyone).
        _dbContext.Problems.RemoveRange(orphans);
        await _dbContext.SaveChangesAsync();
    }

    private static void EnsureValidDates(DateTime startAt, DateTime endAt)
    {
        if (startAt == default || endAt == default)
            throw new AppException(
                "INVALID_CONTEST_DATES",
                "A contest needs both a start and an end date.",
                StatusCodes.Status400BadRequest);

        if (endAt <= startAt)
            throw new AppException(
                "INVALID_CONTEST_DATES",
                "A contest must end after it starts.",
                StatusCodes.Status400BadRequest);
    }

    /// <summary>
    /// Loads the problems requested for a contest. Ids that do not exist, are deleted, or
    /// (for a trainer) are neither the trainer's own nor published bank problems are
    /// rejected together in one error. Problems already attached are left untouched.
    /// </summary>
    private async Task<List<Problem>> ResolveAttachableProblemsAsync(
        IEnumerable<int> requestedIds, IReadOnlyCollection<int> alreadyAttachedIds, bool isAdmin, int? trainerId)
    {
        var ids = requestedIds.Distinct().ToList();

        var problems = await _dbContext.Problems
            .Where(p => ids.Contains(p.ID) && !p.IsDeleted)
            .ToListAsync();

        var rejected = ids
            .Except(problems.Select(p => p.ID))
            .Except(alreadyAttachedIds)
            .ToList();

        if (!isAdmin)
            rejected.AddRange(problems
                .Where(p => !alreadyAttachedIds.Contains(p.ID) && !ProblemAccessService.TrainerMayAttach(p, trainerId))
                .Select(p => p.ID));

        if (rejected.Count > 0)
            throw new AppException(
                "INVALID_PROBLEM_IDS",
                $"These problems do not exist or cannot be added to this contest: {string.Join(", ", rejected.Order())}.",
                StatusCodes.Status400BadRequest);

        return problems;
    }

    private async Task<bool> CanTrainerManageContestAsync(int contestId, int? contestTrainerId, int? myTrainerId)
    {
        if (myTrainerId == null) return false;
        if (contestTrainerId == myTrainerId) return true;

        return await _dbContext.GroupContests
            .AnyAsync(gc => gc.ContestId == contestId && gc.Group.TrainerId == myTrainerId);
    }

}