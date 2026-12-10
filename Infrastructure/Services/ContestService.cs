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

        if (trainerId == null && !isAdmin)
        {
            throw new AppException($"You must be a Trainer to create a contest", StatusCodes.Status403Forbidden);
        }

        if (createContestDTO.GroupId <= 0)
            throw new AppException("GROUP_REQUIRED", "A contest must be assigned to a group.", StatusCodes.Status400BadRequest);

        await using var transaction = await _dbContext.Database.BeginTransactionAsync();
        await _stats.LockGroupsAsync([createContestDTO.GroupId]);

        var group = await _dbContext.Groups
            .FirstOrDefaultAsync(g => g.Id == createContestDTO.GroupId);
        if (group == null)
            throw new AppException($"Group with ID {createContestDTO.GroupId} not found", StatusCodes.Status404NotFound);

        if (group.IsArchived)
            throw new AppException("GROUP_ARCHIVED", "This group is archived and can no longer be changed.", StatusCodes.Status409Conflict);

        if (!isAdmin && group.TrainerId != trainerId)
            throw new AppException("You can only assign contests to your own groups.", StatusCodes.Status403Forbidden);

        var startAt = createContestDTO.StartAt ?? default;
        var endAt = createContestDTO.EndAt ?? default;
        EnsureValidDates(startAt, endAt);

        var problems = await ResolveAttachableProblemsAsync(createContestDTO.ProblemIds, [], isAdmin, trainerId);

        var contest = new Contest
        {
            Title = createContestDTO.Title,
            Description = createContestDTO.Description,
            TrainerId = trainerId,
            Status = ContestStatus.Upcoming,
            Difficulty = createContestDTO.Difficulty,
            Problems = problems,
            StartAt = startAt,
            EndAt = endAt
        };

        _dbContext.Contests.Add(contest);
        _dbContext.GroupContests.Add(new GroupContest { Group = group, Contest = contest, AddDate = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) });
        await _dbContext.SaveChangesAsync();
        await transaction.CommitAsync();
        return contest;

    }
    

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

        var eligible = await _access.IsEligibleAsync(contestId, studentId.Value);
        var ownHistoryOnly = !eligible && await _access.HasParticipatedAsync(contestId, studentId.Value);
        if (!eligible && !ownHistoryOnly)
            throw new AppException("You are not enrolled in a group for this contest", StatusCodes.Status403Forbidden);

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

        if (_access.IsStudent && cancelled &&
            !ContestLifecycle.WasCancelledAfterStart(contest.Status, contest.StartAt, contest.CancelledAt))
            return new List<ContestLeaderboardEntryDTO>();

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

        await using var transaction = await _dbContext.Database.BeginTransactionAsync();
        await _stats.LockContestAsync(contestId, exclusive: true);

        var contest = await _dbContext.Contests
            .Include(c => c.Problems)
            .FirstOrDefaultAsync(c => c.Id == contestId && !c.IsDeleted);

        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        if (!isAdmin && !await CanTrainerManageContestAsync(contestId, contest.TrainerId, trainerId))
            throw new AppException("You are not authorized to update this contest", StatusCodes.Status403Forbidden);

        var state = ContestLifecycle.GetStatus(contest, _time.GetUtcNow().UtcDateTime);

        if (state == ContestStatus.Cancelled)
            throw ContestCancelled();

        if (state == ContestStatus.Ended)
            throw new AppException(
                "CONTEST_ENDED",
                "This contest has ended and can no longer be edited.",
                StatusCodes.Status403Forbidden);

        if (dto.Status == ContestStatus.Cancelled)
            throw new AppException(
                "USE_CANCEL_ACTION",
                "A contest is cancelled with the cancel action, not by editing its status.",
                StatusCodes.Status400BadRequest);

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

        ApplyTitleAndDescription(contest, dto);

        if (dto.Difficulty.HasValue)
            contest.Difficulty = dto.Difficulty.Value;

        if (dto.StartAt.HasValue)
            contest.StartAt = dto.StartAt.Value;

        if (dto.EndAt.HasValue)
            contest.EndAt = dto.EndAt.Value;

        if (dto.StartAt.HasValue || dto.EndAt.HasValue)
            EnsureValidDates(contest.StartAt, contest.EndAt);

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
            var alreadyAttached = contest.Problems.Select(p => p.ID).ToList();
            var problems = await ResolveAttachableProblemsAsync(dto.ProblemIds, alreadyAttached, isAdmin, trainerId);

            var keptDeleted = contest.Problems.Where(p => p.IsDeleted).ToList();

            removedProblemIds = contest.Problems
                .Where(p => !p.IsDeleted)
                .Select(p => p.ID)
                .Except(problems.Select(p => p.ID))
                .ToList();

            contest.Problems = problems.Concat(keptDeleted).ToList();
        }

        await _dbContext.SaveChangesAsync();

        await DeleteOrphanedContestProblemsAsync(removedProblemIds);

        await transaction.CommitAsync();
        return await BuildContestDtoAsync(contest);
    }

    private static void ApplyTitleAndDescription(Contest contest, UpdateContestDTO dto)
    {
        if (dto.Title != null)
            contest.Title = dto.Title;

        if (dto.Description != null)
            contest.Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description;
    }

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

        await using (var transaction = await _dbContext.Database.BeginTransactionAsync())
        {
            await _stats.LockContestAsync(contestId, exclusive: true);

            await _dbContext.Entry(contest).ReloadAsync();
            if (_dbContext.Entry(contest).State == EntityState.Detached || contest.IsDeleted)
                throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);
            EnsureCancellable(contest);

            var studentIds = await _dbContext.ProblemStudents
                .Where(ps => ps.ContestId == contestId).Select(ps => ps.StudentId).Distinct().ToListAsync();
            var problemIds = await _dbContext.ProblemStudents
                .Where(ps => ps.ContestId == contestId).Select(ps => ps.ProblemId).Distinct().ToListAsync();
            await _stats.LockAsync(studentIds, problemIds);

            contest.Status = ContestStatus.Cancelled;
            contest.CancelledAt = _time.GetUtcNow().UtcDateTime;
            await _dbContext.SaveChangesAsync();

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

        await using var transaction = await _dbContext.Database.BeginTransactionAsync();
        await _stats.LockContestAsync(contestId, exclusive: true);

        var contest = await _dbContext.Contests
            .FirstOrDefaultAsync(c => c.Id == contestId && !c.IsDeleted);

        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        if (!isAdmin && !await CanTrainerManageContestAsync(contestId, contest.TrainerId, trainerId))
            throw new AppException("You are not authorized to delete this contest", StatusCodes.Status403Forbidden);

        if (ContestLifecycle.GetStatus(contest, _time.GetUtcNow().UtcDateTime) == ContestStatus.Running)
            throw new AppException(
                "CONTEST_RUNNING",
                "A running contest cannot be archived. If it has to be stopped, cancel it.",
                StatusCodes.Status409Conflict);

        contest.IsDeleted = true;
        contest.DeletedAt = _time.GetUtcNow().UtcDateTime;
        await _dbContext.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private async Task DeleteOrphanedContestProblemsAsync(IReadOnlyCollection<int> problemIds)
    {
        if (problemIds.Count == 0) return;

        var orphans = await _dbContext.Problems
            .Where(p => problemIds.Contains(p.ID) && !p.IsBankProblem && !p.Contests.Any() &&
                        !_dbContext.ProblemStudents.Any(ps => ps.ProblemId == p.ID) &&
                        !_dbContext.ProblemBankSubmissions.Any(b => b.ProblemId == p.ID) &&
                        !_dbContext.Problems.Any(v => v.OriginProblemId == p.ID))
            .ToListAsync();

        if (orphans.Count == 0) return;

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