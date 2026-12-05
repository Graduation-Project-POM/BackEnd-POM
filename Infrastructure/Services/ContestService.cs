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
using MIO2.Core.Interfaces;

namespace MIO2.Infrastructure.Services;

public class ContestService:IContestService
{
    private readonly AppDbContext _dbContext;
    private readonly ICurrentUserService _currentUser;

    private readonly TimeProvider _time;

    public ContestService(AppDbContext dbContext,ICurrentUserService currentUserService, TimeProvider timeProvider)
    {
        _dbContext=dbContext;
        _currentUser=currentUserService;
        _time = timeProvider;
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

        var group = await _dbContext.Groups
            .FirstOrDefaultAsync(g => g.Id == createContestDTO.GroupId);
        if (group == null)
            throw new AppException($"Group with ID {createContestDTO.GroupId} not found", StatusCodes.Status404NotFound);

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
        _dbContext.GroupContests.Add(new GroupContest { Group = group, Contest = contest });
        await _dbContext.SaveChangesAsync();
        return contest;

    }
    

    public async Task<AddStudentsToContestResponseDTO> AddStudentToContest(int contestId, AddStudentsToContestDTO dto)
    {

        var contest = await _dbContext.Contests
            .Include(c => c.ContestStudents)
            .Include(c => c.Problems)
            .FirstOrDefaultAsync(c => c.Id == contestId && !c.IsDeleted);
        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        if (ContestLifecycle.IsCancelled(contest.Status))
            throw new AppException(
                "CONTEST_CANCELLED",
                "This contest was cancelled and can no longer be changed.",
                StatusCodes.Status409Conflict);

        // An ended contest is read-only — no further roster changes.
        if (ContestLifecycle.HasEnded(contest.EndAt, _time.GetUtcNow().UtcDateTime))
            throw new AppException(
                "CONTEST_ENDED",
                "This contest has ended and can no longer be edited.",
                StatusCodes.Status403Forbidden);

        var existingStudentIds = contest.ContestStudents
            .Select(cs => cs.StudentId)
            .ToList();

        var newStudentIds = dto.StudentIds
            .Except(existingStudentIds)
            .ToList();

        var students = await _dbContext.Students
            .Where(s => newStudentIds.Contains(s.Id))
            .ToListAsync();

        var missingIds = newStudentIds.Except(students.Select(s => s.Id)).ToList();

        // Seed each new enrollment from existing graded submissions to the
        // contest's problems, so students who already solved problems in the
        // contest's question set arrive with the right Score / ProblemSolved
        // instead of zeros (otherwise the leaderboard understates them until
        // their next grading event).
        var contestProblemIds = contest.Problems.Select(p => p.ID).ToList();
        var studentIdList = students.Select(s => s.Id).ToList();

        var priorSubs = contestProblemIds.Count == 0 || studentIdList.Count == 0
            ? new List<SeedSubmission>()
            : await _dbContext.ProblemStudents
                .Where(ps => ps.ContestId == contestId &&
                             studentIdList.Contains(ps.StudentId) &&
                             contestProblemIds.Contains(ps.ProblemId))
                .Select(ps => new SeedSubmission
                {
                    StudentId = ps.StudentId,
                    ProblemId = ps.ProblemId,
                    Score = ps.Score,
                    Points = ps.Problem.Points
                })
                .ToListAsync();

        var subsByStudent = priorSubs
            .GroupBy(x => x.StudentId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var contestStudents = students.Select(s =>
        {
            int score = 0;
            int solved = 0;
            if (subsByStudent.TryGetValue(s.Id, out var rows))
            {
                score = rows.Where(r => r.Score != null).Sum(r => r.Score!.Value);
                // "Solved" = submitted a solution (see SolvedCounters); one per problem.
                solved = rows.Select(r => r.ProblemId).Distinct().Count();
            }
            return new ContestStudent
            {
                ContestId = contestId,
                StudentId = s.Id,
                ProblemSolved = solved,
                Score = score,
                TimeToFinishTheContest = 0
            };
        });

        _dbContext.ContestStudents.AddRange(contestStudents);
        await _dbContext.SaveChangesAsync();



        return new AddStudentsToContestResponseDTO
        {
            Message = $"{students.Count} students added successfully",
            MissingIds = missingIds
        };
    }
    
    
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


    public async Task<ContestsStudentsResponseDTO> GetContestsStudents(int contestId)
    {
        var contest = await _dbContext.Contests
            .Where(c => c.Id == contestId && !c.IsDeleted)
            .Select(c => new ContestsStudentsResponseDTO
                {
                    ContestStudents = c.ContestStudents.Select(cs => new ContestStudentDto
                    {
                        Id = cs.Id,
                        StudentId = cs.StudentId,
                        StudentName = cs.Student.User.FirstName + " " + cs.Student.User.LastName,
                        ContestId = cs.ContestId,
                        ProblemSolved = cs.ProblemSolved,
                        Score = cs.Score,
                        TimeToFinishTheContest = cs.TimeToFinishTheContest
                    }).ToList()
                        })
            .FirstOrDefaultAsync();
        
        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        return new ContestsStudentsResponseDTO
        {
            ContestStudents=contest.ContestStudents
        };
    }
    
    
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

        // The student may only access a contest that belongs to one of their groups.
        var hasAccess = await _dbContext.GroupContests
            .AnyAsync(gc => gc.ContestId == contestId &&
                            gc.Group.GroupStudents.Any(gs => gs.StudentId == studentId));
        if (!hasAccess)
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
        var contestExists = await _dbContext.Contests.AnyAsync(c => c.Id == contestId && !c.IsDeleted);
        if (!contestExists)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        var role = _currentUser.Role;
        var isAdmin = role == "Admin";

        if (!isAdmin)
        {
            if (role == "Trainer")
            {
                var trainerId = await _dbContext.Trainers
                    .Where(t => t.UserId == _currentUser.UserId)
                    .Select(t => (int?)t.Id)
                    .FirstOrDefaultAsync();

                var canSee = trainerId != null && await _dbContext.GroupContests
                    .AnyAsync(gc => gc.ContestId == contestId && gc.Group.TrainerId == trainerId);
                if (!canSee)
                    throw new AppException("You are not authorized to view this leaderboard", StatusCodes.Status403Forbidden);
            }
            else if (role == "Student")
            {
                var studentId = await _dbContext.Students
                    .Where(s => s.UserId == _currentUser.UserId)
                    .Select(s => (int?)s.Id)
                    .FirstOrDefaultAsync();

                var enrolled = studentId != null && await _dbContext.GroupContests
                    .AnyAsync(gc => gc.ContestId == contestId &&
                                    gc.Group.GroupStudents.Any(gs => gs.StudentId == studentId));
                if (!enrolled)
                    throw new AppException("You are not enrolled in a group for this contest", StatusCodes.Status403Forbidden);
            }
        }

        // Build the participant pool from two sources so the leaderboard is
        // never empty just because no one was explicitly added to
        // ContestStudents: (a) anyone in a group linked to this contest,
        // (b) anyone explicitly enrolled via ContestStudents.
        var problemIds = await _dbContext.Contests
            .Where(c => c.Id == contestId)
            .SelectMany(c => c.Problems.Select(p => p.ID))
            .ToListAsync();

        var groupStudentIds = await _dbContext.GroupContests
            .Where(gc => gc.ContestId == contestId)
            .SelectMany(gc => gc.Group.GroupStudents.Select(gs => gs.StudentId))
            .Distinct()
            .ToListAsync();

        var enrolledStudentIds = await _dbContext.ContestStudents
            .Where(cs => cs.ContestId == contestId)
            .Select(cs => cs.StudentId)
            .ToListAsync();

        var participantIds = groupStudentIds
            .Concat(enrolledStudentIds)
            .Distinct()
            .ToList();

        if (participantIds.Count == 0)
            return new List<ContestLeaderboardEntryDTO>();

        // Compute each participant's score live from ProblemStudents so the
        // leaderboard reflects the latest grades without depending on
        // ContestStudents.Score being kept in sync.
        var participants = await _dbContext.Students
            .Where(s => participantIds.Contains(s.Id))
            .Select(s => new
            {
                StudentId = s.Id,
                FirstName = s.User.FirstName,
                LastName = s.User.LastName,
                Score = _dbContext.ProblemStudents
                    .Where(ps => ps.ContestId == contestId &&
                                 ps.StudentId == s.Id &&
                                 problemIds.Contains(ps.ProblemId) &&
                                 ps.Score != null)
                    .Sum(ps => (int?)ps.Score) ?? 0
            })
            .ToListAsync();

        var rows = participants
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.FirstName)
            .ThenBy(x => x.LastName)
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
                Score = r.Score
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

        if (state == ContestStatus.Running)
        {
            await ApplyRunningContestChangesAsync(contest, dto);
            await _dbContext.SaveChangesAsync();
            return await BuildContestDtoAsync(contest);
        }

        // ── Upcoming: everything may still change ─────────────────────────────

        if (!string.IsNullOrWhiteSpace(dto.Title))
            contest.Title = dto.Title;

        if (!string.IsNullOrWhiteSpace(dto.Description))
            contest.Description = dto.Description;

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

            if (!isAdmin && newGroup.TrainerId != trainerId)
                throw new AppException("You can only assign contests to your own groups.", StatusCodes.Status403Forbidden);

            var links = await _dbContext.GroupContests
                .Where(gc => gc.ContestId == contest.Id)
                .ToListAsync();

            if (links.Count != 1 || links[0].GroupId != newGroup.Id)
            {
                _dbContext.GroupContests.RemoveRange(links);
                _dbContext.GroupContests.Add(new GroupContest { GroupId = newGroup.Id, ContestId = contest.Id });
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

        await _dbContext.SaveChangesAsync();

        // The contest's problem set changed, so each participant's solved count may too.
        if (dto.ProblemIds != null)
        {
            await _dbContext.RecomputeContestSolvedAsync([contest.Id]);
            await _dbContext.SaveChangesAsync();
        }

        // Problems created inside a contest (not bank problems) only exist for
        // that contest. Once unlinked they are unreachable from the UI but would
        // still hold their title, blocking a new problem with the same name.
        await DeleteOrphanedContestProblemsAsync(removedProblemIds);

        return await BuildContestDtoAsync(contest);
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

        if (!string.IsNullOrWhiteSpace(dto.Title))
            contest.Title = dto.Title;

        if (!string.IsNullOrWhiteSpace(dto.Description))
            contest.Description = dto.Description;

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

        var now = _time.GetUtcNow().UtcDateTime;
        var state = ContestLifecycle.GetStatus(contest, now);

        if (state == ContestStatus.Cancelled)
            throw ContestCancelled();

        if (state == ContestStatus.Ended)
            throw new AppException(
                "CONTEST_ENDED",
                "This contest has ended and can no longer be cancelled.",
                StatusCodes.Status403Forbidden);

        contest.Status = ContestStatus.Cancelled;
        contest.CancelledAt = now;
        await _dbContext.SaveChangesAsync();

        return await BuildContestDtoAsync(contest);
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

        var contest = await _dbContext.Contests
            .FirstOrDefaultAsync(c => c.Id == contestId && !c.IsDeleted);

        if (contest == null)
            throw new AppException($"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        if (!isAdmin && !await CanTrainerManageContestAsync(contestId, contest.TrainerId, trainerId))
            throw new AppException("You are not authorized to delete this contest", StatusCodes.Status403Forbidden);

        // Archive (soft-delete) instead of removing the row: the contest disappears
        // from every list (queries exclude IsDeleted), but its submissions, grades,
        // participants and problem links stay intact and linked to it.
        contest.IsDeleted = true;
        contest.DeletedAt = _time.GetUtcNow().UtcDateTime;
        await _dbContext.SaveChangesAsync();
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
                        !_dbContext.ProblemBankSubmissions.Any(b => b.ProblemId == p.ID))
            .ToListAsync();

        if (orphans.Count == 0) return;

        var orphanIds = orphans.Select(p => p.ID).ToList();
        var affectedStudentIds = await _dbContext.ProblemBankSubmissions
            .Where(s => orphanIds.Contains(s.ProblemId)).Select(s => s.StudentId)
            .Union(_dbContext.ProblemStudents.Where(s => orphanIds.Contains(s.ProblemId)).Select(s => s.StudentId))
            .ToListAsync();

        _dbContext.Problems.RemoveRange(orphans);
        await _dbContext.SaveChangesAsync();

        // Their submissions are gone, so those students' solved counts drop.
        foreach (var studentId in affectedStudentIds.Distinct())
            await _dbContext.RecomputeStudentSolvedAsync(studentId);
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

    private sealed class SeedSubmission
    {
        public int StudentId { get; set; }
        public int ProblemId { get; set; }
        public int? Score { get; set; }
        public int Points { get; set; }
    }

    private async Task<bool> CanTrainerManageContestAsync(int contestId, int? contestTrainerId, int? myTrainerId)
    {
        if (myTrainerId == null) return false;
        if (contestTrainerId == myTrainerId) return true;

        return await _dbContext.GroupContests
            .AnyAsync(gc => gc.ContestId == contestId && gc.Group.TrainerId == myTrainerId);
    }

}