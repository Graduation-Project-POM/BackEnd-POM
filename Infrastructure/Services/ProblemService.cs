using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Settings;
using MIO.Core.DTOs.ProblemDTOs;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Core.Entities;
using MIO2.Core.Interfaces;

public class ProblemService : IProblemServices
{
    private readonly AppDbContext _context;
   // private readonly IS3Service _s3Service;
    private readonly ICurrentUserService _currentUser;
    
    // public ProblemService(AppDbContext context, IS3Service s3Service, ICurrentUserService currentUser)
    // {
    //     _context = context;
    //     _s3Service = s3Service;
    //     _currentUser = currentUser;
    // }
    
    private readonly TimeProvider _time;

    public ProblemService(AppDbContext context, ICurrentUserService currentUser, TimeProvider timeProvider)
    {
        _context = context;
        _currentUser = currentUser;
        _time = timeProvider;
    }

    internal static List<ProblemExampleDto>? DeserializeExamples(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<ProblemExampleDto>>(json); }
        catch { return null; }
    }

    private static string? SerializeExamples(List<ProblemExampleDto>? examples)
    {
        if (examples == null || examples.Count == 0) return null;
        return JsonSerializer.Serialize(examples);
    }

    public async Task<IEnumerable<ProblemResponseDTO>> GetAll()
    {
       

        var role = _currentUser.Role;
        var isAdmin = role == "Admin";

        int? myTrainerId = null;
        if (role == "Trainer")
        {
            var trainer = await _context.Trainers
                .FirstOrDefaultAsync(t => t.UserId == _currentUser.UserId);
            myTrainerId = trainer?.Id;
        }

        var query = _context.Problems.Where(p => p.IsBankProblem && p.IsBankVisible && !p.IsDeleted);

        if (role == "Student")
        {
            query = query.Where(p => p.IsPublished);
        }
        else if (role == "Trainer")
        {
            query = query.Where(p => p.IsPublished || (myTrainerId != null && p.TrainerID == myTrainerId));
        }

        var rows = await query.Select(p => new
        {
            p.ID,
            p.Title,
            p.Statement,
            p.Constraints,
            ExamplesJson = p.Examples,
            p.Difficulty,
            PhotoUrl = string.IsNullOrEmpty(p.PhotoFileKey) ? null : p.PhotoFileKey,
            p.Topic,
            p.IsPublished,
            PublisherName = p.Trainer != null ? p.Trainer.User.FirstName + " " + p.Trainer.User.LastName : null,
            CanModify = isAdmin || (myTrainerId != null && p.TrainerID == myTrainerId),
            Points = p.Points,
            SolvedCount = p.SolvedCount,
            SubmissionCount = _context.ProblemBankSubmissions.Count(s => s.ProblemId == p.ID)
                            + _context.ProblemStudents.Count(s => s.ProblemId == p.ID),
            CommentCount = _context.ProblemComments.Count(c => c.ProblemId == p.ID)
        }).ToListAsync();

        return rows.Select(r => new ProblemResponseDTO
        {
            ID = r.ID,
            Title = r.Title,
            Statement = r.Statement,
            Constraints = r.Constraints,
            Examples = DeserializeExamples(r.ExamplesJson),
            Difficulty = r.Difficulty,
            PhotoUrl = r.PhotoUrl,
            Topic = r.Topic,
            IsPublished = r.IsPublished,
            PublisherName = r.PublisherName,
            CanModify = r.CanModify,
            Points = r.Points,
            SolvedCount = r.SolvedCount,
            SubmissionCount = r.SubmissionCount,
            CommentCount = r.CommentCount
        });
    }

    public async Task<ProblemResponseDTO> GetById(int id)
    {
        var p = await _context.Problems
            .Include(x => x.Trainer).ThenInclude(t => t.User)
            .FirstOrDefaultAsync(x => x.ID == id && !x.IsDeleted);

        if (p == null)
        {
            throw new AppException(
                $"Problem with ID {id} not found",
                StatusCodes.Status404NotFound);
        }

        var role = _currentUser.Role;
        var isAdmin = role == "Admin";
        int? myTrainerId = null;
        if (role == "Trainer")
        {
            myTrainerId = (await _context.Trainers
                .FirstOrDefaultAsync(t => t.UserId == _currentUser.UserId))?.Id;
        }

        // Contest-only problems are not exposed through the Problem Bank lookup
        // for students — they have separate per-contest endpoints. Admin and the
        // contest's owning trainer can still fetch the record (needed for the
        // contest's Edit Problem flow).
        // A trainer may also read problems of contests they manage, e.g. to view a
        // problem's full details from their group page even if another user created it.
        var managesContainingContest = await TrainerManagesContestContainingAsync(id, myTrainerId);

        if (!p.IsBankProblem)
        {
            var owns = myTrainerId != null && p.TrainerID == myTrainerId;
            if (!isAdmin && !owns && !managesContainingContest)
                throw new AppException(
                    $"Problem with ID {id} not found",
                    StatusCodes.Status404NotFound);
        }

        if (role == "Student" && !p.IsPublished)
        {
            throw new AppException(
                $"Problem with ID {id} not found",
                StatusCodes.Status404NotFound);
        }

        if (role == "Trainer" && !p.IsPublished && !managesContainingContest && (myTrainerId == null || p.TrainerID != myTrainerId))
        {
            throw new AppException(
                $"Problem with ID {id} not found",
                StatusCodes.Status404NotFound);
        }

        if (!p.IsBankVisible)
        {
            var ownsProblem = myTrainerId != null && p.TrainerID == myTrainerId;
            if (!isAdmin && !ownsProblem && !managesContainingContest)
                throw new AppException(
                    $"Problem with ID {id} not found",
                    StatusCodes.Status404NotFound);
        }

        return new ProblemResponseDTO
        {
            ID = p.ID,
            Title = p.Title,
            Statement = p.Statement,
            Constraints = p.Constraints,
            Examples = DeserializeExamples(p.Examples),
            Difficulty = p.Difficulty,
            Topic = p.Topic,
            IsPublished = p.IsPublished,
            PublisherName = p.Trainer != null ? p.Trainer.User.FirstName + " " + p.Trainer.User.LastName : null,
            CanModify = isAdmin || (myTrainerId != null && p.TrainerID == myTrainerId),
            PhotoUrl = string.IsNullOrEmpty(p.PhotoFileKey) ? null : p.PhotoFileKey,
            Points = p.Points,
            SolvedCount = p.SolvedCount
        };
    }

    public async Task<int> Create(CreateProblemDto dto)
    {
       var userID=_currentUser.UserId;
       var isAdmin = _currentUser.Role == "Admin";
       var trainer=await _context.Trainers.FirstOrDefaultAsync(t => t.UserId == userID);

        if (trainer == null && !isAdmin)
        {
            if (_currentUser.Role == "Trainer")
            {
                trainer = new Trainer { UserId = userID, Specialization = "" };
                _context.Trainers.Add(trainer);
                await _context.SaveChangesAsync();
            }
            else
            {
                throw new AppException(
                    "Invalid TrainerID. Trainer does not exist.",
                    StatusCodes.Status404NotFound);
            }
        }


        var problem = new Problem
        {
            Title = dto.Title,
            Statement = dto.Statement ?? "",
            Constraints = dto.Constraints,
            Examples = SerializeExamples(dto.Examples),
            Difficulty = dto.Difficulty,
            Topic = dto.Topic,
            PhotoFileKey = dto.PhotoFileKey,
            TrainerID = trainer?.Id,
            Points = dto.Points,
            IsBankVisible = dto.IsBankVisible,
            IsPublished = dto.IsPublished!.Value,
            IsBankProblem = dto.IsBankProblem,
            CreatedAt = _time.GetUtcNow().UtcDateTime
        };

        _context.Problems.Add(problem);
        await _context.SaveChangesAsync();

        return problem.ID;
    }

    public async Task<bool> Update(int id, UpdateProblemDto dto)
    {
        var problem = await _context.Problems.FindAsync(id);

        if (problem == null || problem.IsDeleted)
        {
            throw new AppException(
                $"Problem with ID {id} not found",
                StatusCodes.Status404NotFound);
        }

        // Admins can edit any problem. A trainer can edit only problems they created;
        // problems created by others (e.g. in a contest assigned to their group) are read-only.
        if (_currentUser.Role == "Trainer")
        {
            var trainerId = await _context.Trainers
                .Where(t => t.UserId == _currentUser.UserId)
                .Select(t => (int?)t.Id)
                .FirstOrDefaultAsync();
            var owns = trainerId != null && problem.TrainerID == trainerId;
            if (!owns)
            {
                throw new AppException(
                    "FORBIDDEN",
                    "You can only edit problems you created.",
                    StatusCodes.Status403Forbidden);
            }
        }

        problem.PhotoFileKey = string.IsNullOrWhiteSpace(dto.PhotoFileKey)
            ? null
            : dto.PhotoFileKey;

        problem.Title = dto.Title;
        problem.Statement = dto.Statement ?? problem.Statement;
        problem.Constraints = dto.Constraints;
        problem.Examples = SerializeExamples(dto.Examples);
        problem.Difficulty = dto.Difficulty;
        problem.Topic = dto.Topic;
        problem.Points = dto.Points;
        problem.IsPublished = dto.IsPublished!.Value;
        problem.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        await _context.SaveChangesAsync();

        await _context.RecomputeProblemSolvedAsync(problem.ID);
        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<bool> Delete(int id)
    {
        var problem = await _context.Problems.FindAsync(id);

        if (problem == null || problem.IsDeleted)
        {
            throw new AppException(
                $"Problem with ID {id} not found",
                StatusCodes.Status404NotFound);
        }

        if (_currentUser.Role == "Trainer")
        {
            var trainer = await _context.Trainers
                .FirstOrDefaultAsync(t => t.UserId == _currentUser.UserId);
            if (trainer == null || problem.TrainerID != trainer.Id)
            {
                throw new AppException(
                    "You can only delete problems you created",
                    StatusCodes.Status403Forbidden);
            }
        }


        // Students may be answering it right now: a problem can't be deleted while a
        // running contest contains it. Editing it stays allowed.
        var now = _time.GetUtcNow().UtcDateTime;
        var inRunningContest = await _context.Contests.AnyAsync(c =>
            !c.IsDeleted && c.Status != ContestStatus.Cancelled &&
            c.StartAt <= now && now < c.EndAt &&
            c.Problems.Any(p => p.ID == id));
        if (inRunningContest)
            throw new AppException(
                "PROBLEM_IN_RUNNING_CONTEST",
                "This problem is part of a running contest and can't be deleted until the contest ends. You can still edit it.",
                StatusCodes.Status409Conflict);

        // A problem with any submission (contest or Problem Bank, graded or not) is
        // soft-deleted: hidden from every problem list and closed to new submissions,
        // while its submissions, grades, contest links and counters stay untouched.
        var hasSubmissions =
            await _context.ProblemStudents.AnyAsync(s => s.ProblemId == id) ||
            await _context.ProblemBankSubmissions.AnyAsync(s => s.ProblemId == id);
        if (hasSubmissions)
        {
            problem.IsDeleted = true;
            problem.DeletedAt = _time.GetUtcNow().UtcDateTime;
            await _context.SaveChangesAsync();
            return true;
        }

        // No submissions: nothing to preserve, so the row is removed.
        var affectedStudentIds = await _context.ProblemBankSubmissions
            .Where(s => s.ProblemId == id).Select(s => s.StudentId)
            .Union(_context.ProblemStudents.Where(s => s.ProblemId == id).Select(s => s.StudentId))
            .ToListAsync();
        var affectedContestIds = await _context.Contests
            .Where(c => c.Problems.Any(p => p.ID == id))
            .Select(c => c.Id)
            .ToListAsync();

        _context.Problems.Remove(problem);
        await _context.SaveChangesAsync();

        foreach (var studentId in affectedStudentIds.Distinct())
            await _context.RecomputeStudentSolvedAsync(studentId);
        await _context.RecomputeContestSolvedAsync(affectedContestIds);
        await _context.SaveChangesAsync();

        return true;
    }
    
    
    
    public async Task<SubmitSolutionResponseDto> SubmitSolution(int problemId, SubmitSolutionDto dto)
    {
        var problem = await _context.Problems.FindAsync(problemId);
        if (problem == null || problem.IsDeleted)
            throw new AppException($"Problem with ID {problemId} not found", StatusCodes.Status404NotFound);

        var userId = _currentUser.UserId;
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == userId);

        if (student == null)
        {
            var user = await _context.Users.FindAsync(userId);
            if (user == null || user.RoleID != Role.Student)
                throw new AppException("Only students can submit solutions", StatusCodes.Status403Forbidden);

            student = new Student
            {
                UserId = userId,
                GradeLevel = "",
                City = "",
                SchoolName = "",
                NationalId = "",
                IsAccepted = true
            };
            _context.Students.Add(student);
            await _context.SaveChangesAsync();
        }

        // A problem can be reused in several contests, so the request must say which
        // contest the student is answering in; the submission belongs to that contest only.
        if (dto.ContestId is not > 0)
            throw new AppException(
                "CONTEST_REQUIRED",
                "Specify the contest this solution is submitted for.",
                StatusCodes.Status400BadRequest);
        var contestId = dto.ContestId.Value;

        await EnsureCanSubmitToContestAsync(contestId, problemId, student.Id);

        if (string.IsNullOrWhiteSpace(dto.SolutionText) && string.IsNullOrWhiteSpace(dto.PhotoFileKey))
            throw new AppException("You must provide a solution text or a photo", StatusCodes.Status400BadRequest);

        // One submission per student per problem per contest. Resubmitting edits it —
        // but only until it has been graded; after that the solution is final.
        var submission = await _context.ProblemStudents
            .FirstOrDefaultAsync(ps => ps.ContestId == contestId && ps.ProblemId == problemId && ps.StudentId == student.Id);

        if (submission != null)
        {
            EnsureNotGraded(submission);
            submission.SubmittedSolutionText = dto.SolutionText;
            submission.SubmittedSolutionPhotoKey = dto.PhotoFileKey;
            submission.SubmittedAt = _time.GetUtcNow().UtcDateTime;
        }
        else
        {
            submission = new ProblemStudent
            {
                ContestId = contestId,
                ProblemId = problemId,
                StudentId = student.Id,
                SubmittedSolutionText = dto.SolutionText,
                SubmittedSolutionPhotoKey = dto.PhotoFileKey,
                SubmittedAt = _time.GetUtcNow().UtcDateTime
            };
            _context.ProblemStudents.Add(submission);
        }
        await _context.SaveChangesAsync();

        await RecomputeAggregatesAsync(problemId, student.Id, contestId);
        await _context.SaveChangesAsync();

        return new SubmitSolutionResponseDto
        {
            SubmissionId = submission.Id,
            ProblemId = submission.ProblemId,
            ContestId = submission.ContestId,
            StudentId = submission.StudentId,
            SolutionText = submission.SubmittedSolutionText,
            PhotoUrl = submission.SubmittedSolutionPhotoKey,
            SubmittedAt = submission.SubmittedAt
        };
    }

    public async Task<IEnumerable<SubmissionResponseDto>> GetSubmissions(int problemId, int? contestId = null)
    {
        var problem = await _context.Problems.FindAsync(problemId);
        if (problem == null)
            throw new AppException($"Problem with ID {problemId} not found", StatusCodes.Status404NotFound);

        // Grading view (trainers/admins only), scoped to the contests the caller may
        // grade: an admin sees every contest, a trainer only the contests they created.
        // With contestId, only that contest's submissions are returned.
        var query = _context.ProblemStudents.Where(ps => ps.ProblemId == problemId);

        if (contestId != null)
        {
            var contest = await _context.Contests
                .Where(c => c.Id == contestId && !c.IsDeleted)
                .Select(c => new { c.TrainerId })
                .FirstOrDefaultAsync()
                ?? throw new AppException("CONTEST_NOT_FOUND", $"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);
            await EnsureCanGradeContestAsync(contest.TrainerId);
            query = query.Where(ps => ps.ContestId == contestId);
        }
        else if (_currentUser.Role != "Admin")
        {
            var myTrainerId = await CurrentTrainerIdOrThrowAsync();
            var ownsAContest = await _context.Contests
                .AnyAsync(c => !c.IsDeleted && c.TrainerId == myTrainerId && c.Problems.Any(p => p.ID == problemId));
            if (!ownsAContest)
                throw new AppException(
                    "NOT_CONTEST_OWNER",
                    "Only the trainer who created this contest can grade its submissions.",
                    StatusCodes.Status403Forbidden);
            query = query.Where(ps => ps.Contest.TrainerId == myTrainerId);
        }

        // Drafts are included: "draft" only hides a solution from other students;
        // the trainer still has to see and grade every submission. IsPublished is
        // returned so the UI can tell drafts apart. Submissions of archived contests
        // are left out: they can no longer be graded.
        return await query
            .Where(ps => !ps.Contest.IsDeleted)
            .OrderByDescending(ps => ps.SubmittedAt)
            .Select(ps => new SubmissionResponseDto
            {
                Id = ps.Id,
                ProblemId = ps.ProblemId,
                StudentId = ps.StudentId,
                ContestId = ps.ContestId,
                ContestTitle = ps.Contest.Title,
                StudentName = ps.Student.User.FirstName + " " + ps.Student.User.LastName,
                StudentEmail = ps.Student.User.Email,
                SolutionText = ps.SubmittedSolutionText,
                PhotoUrl = ps.SubmittedSolutionPhotoKey,
                Grade = ps.Score,
                Feedback = ps.Feedback,
                GradedAt = ps.GradedAt,
                SubmittedAt = ps.SubmittedAt,
                ProblemPoints = problem.Points,
                IsPublished = ps.IsPublished
            })
            .ToListAsync();
    }

    public async Task<SubmissionResponseDto> GradeSubmission(int submissionId, GradeSubmissionDto dto)
    {
        var submission = await _context.ProblemStudents
            .Include(ps => ps.Student).ThenInclude(s => s.User)
            .Include(ps => ps.Problem)
            .FirstOrDefaultAsync(ps => ps.Id == submissionId);

        if (submission == null)
            throw new AppException($"Submission with ID {submissionId} not found", StatusCodes.Status404NotFound);

        var problem = submission.Problem;

        // The submission belongs to exactly one contest: that contest's creator
        // grades it, and only after that contest has finished (Admin included).
        var contest = await _context.Contests
            .Where(c => c.Id == submission.ContestId && !c.IsDeleted)
            .Select(c => new { c.TrainerId, c.EndAt })
            .FirstOrDefaultAsync()
            ?? throw new AppException(
                "CONTEST_NOT_FOUND",
                "The contest this submission belongs to no longer exists or was archived.",
                StatusCodes.Status404NotFound);

        await EnsureCanGradeContestAsync(contest.TrainerId);

        var now = _time.GetUtcNow().UtcDateTime;
        if (contest.EndAt >= now)
            throw new AppException(
                "CONTEST_NOT_ENDED",
                "You can grade submissions only after the contest has ended.",
                StatusCodes.Status403Forbidden);

        // A score is always required to grade; feedback alone can't be saved.
        if (dto.Grade == null)
            throw new AppException(
                "SCORE_REQUIRED",
                string.IsNullOrWhiteSpace(dto.Feedback)
                    ? "Enter a score to grade this submission."
                    : "Enter a score before saving feedback.",
                StatusCodes.Status400BadRequest);

        if (dto.Grade < 0 || dto.Grade > problem.Points)
            throw new AppException(
                "GRADE_OUT_OF_RANGE",
                $"Grade must be between 0 and {problem.Points} for this problem.",
                StatusCodes.Status400BadRequest);

        submission.Score = dto.Grade.Value;
        submission.Feedback = dto.Feedback;
        submission.GradedAt = _time.GetUtcNow().UtcDateTime;
        await _context.SaveChangesAsync();

        await RecomputeAggregatesAsync(problem.ID, submission.StudentId, submission.ContestId);
        await _context.SaveChangesAsync();

        return MapSubmission(submission, problem.Points);
    }

    public async Task<IEnumerable<SubmissionResponseDto>> GetMySubmissions()
    {
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null)
            return new List<SubmissionResponseDto>();

        // The student's own history keeps submissions of archived contests.
        return await _context.ProblemStudents
            .Where(ps => ps.StudentId == student.Id)
            .OrderByDescending(ps => ps.SubmittedAt)
            .Select(ps => new SubmissionResponseDto
            {
                Id = ps.Id,
                ProblemId = ps.ProblemId,
                StudentId = ps.StudentId,
                ContestId = ps.ContestId,
                ContestTitle = ps.Contest.Title,
                StudentName = ps.Student.User.FirstName + " " + ps.Student.User.LastName,
                StudentEmail = ps.Student.User.Email,
                SolutionText = ps.SubmittedSolutionText,
                PhotoUrl = ps.SubmittedSolutionPhotoKey,
                Grade = ps.Score,
                Feedback = ps.Feedback,
                GradedAt = ps.GradedAt,
                SubmittedAt = ps.SubmittedAt,
                ProblemTitle = ps.Problem.Title,
                ProblemTopic = ps.Problem.Topic,
                ProblemStatement = ps.Problem.Statement,
                ProblemDifficulty = ps.Problem.Difficulty,
                ProblemPoints = ps.Problem.Points
            })
            .ToListAsync();
    }

    /// <summary>
    /// True when the trainer manages at least one contest that contains the
    /// problem: a contest they created, or one attached to a group they lead.
    /// Same rule as ContestService.CanTrainerManageContestAsync. Used for both
    /// viewing (GetById) and editing (Update) contest problems.
    /// </summary>
    private async Task<bool> TrainerManagesContestContainingAsync(int problemId, int? trainerId)
    {
        if (trainerId == null) return false;
        return await _context.Contests
            .AnyAsync(c => !c.IsDeleted && c.Problems.Any(p => p.ID == problemId) &&
                           (c.TrainerId == trainerId ||
                            _context.GroupContests.Any(gc => gc.ContestId == c.Id && gc.Group.TrainerId == trainerId)));
    }

    /// <summary>
    /// Server-side rules for creating, updating or withdrawing a contest submission in one
    /// specific contest: the contest exists (not archived), contains the problem, has the
    /// student as a participant, is not cancelled and is running now (StartAt &lt;= UtcNow &lt; EndAt).
    /// Participants are the same as for the contest pages and leaderboard: members of a group
    /// linked to the contest, or students enrolled directly in ContestStudents.
    /// </summary>
    private async Task EnsureCanSubmitToContestAsync(int contestId, int problemId, int studentId)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        var contest = await _context.Contests
            .Where(c => c.Id == contestId && !c.IsDeleted)
            .Select(c => new
            {
                c.Status,
                c.StartAt,
                c.EndAt,
                HasProblem = c.Problems.Any(p => p.ID == problemId && !p.IsDeleted),
                IsParticipant =
                    _context.GroupContests.Any(gc => gc.ContestId == c.Id &&
                                                     gc.Group.GroupStudents.Any(gs => gs.StudentId == studentId)) ||
                    c.ContestStudents.Any(cs => cs.StudentId == studentId),
            })
            .FirstOrDefaultAsync();

        if (contest == null)
            throw new AppException("CONTEST_NOT_FOUND", $"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);

        if (!contest.HasProblem)
        {
            var inAnyContest = await _context.Contests.AnyAsync(c => !c.IsDeleted && c.Problems.Any(p => p.ID == problemId && !p.IsDeleted));
            throw inAnyContest
                ? new AppException(
                    "PROBLEM_NOT_IN_CONTEST",
                    "This problem is not part of the selected contest.",
                    StatusCodes.Status400BadRequest)
                : new AppException(
                    "NOT_A_CONTEST_PROBLEM",
                    "This problem does not belong to any contest. Problem bank solutions are submitted through the problem bank.",
                    StatusCodes.Status400BadRequest);
        }

        if (!contest.IsParticipant)
            throw new AppException(
                "NOT_CONTEST_PARTICIPANT",
                "You are not a participant in this contest.",
                StatusCodes.Status403Forbidden);

        if (contest.Status == ContestStatus.Cancelled)
            throw new AppException(
                "CONTEST_CANCELLED",
                "This contest has been cancelled; submissions are closed.",
                StatusCodes.Status409Conflict);

        if (now < contest.StartAt)
            throw new AppException(
                "CONTEST_NOT_STARTED",
                "The contest has not started yet; submissions open when it starts.",
                StatusCodes.Status409Conflict);

        if (now >= contest.EndAt)
            throw new AppException(
                "CONTEST_ENDED",
                "The contest has ended; submissions are closed.",
                StatusCodes.Status409Conflict);
    }

    /// <summary>A graded contest submission is final: the student can no longer change or delete it.</summary>
    private static void EnsureNotGraded(ProblemStudent submission)
    {
        if (submission.Score != null)
            throw new AppException(
                "SUBMISSION_GRADED",
                "Your solution has already been graded and can no longer be changed.",
                StatusCodes.Status403Forbidden);
    }

    private async Task<int> CurrentTrainerIdOrThrowAsync()
    {
        if (_currentUser.Role != "Trainer")
            throw new AppException("FORBIDDEN", "Only trainers can grade submissions.", StatusCodes.Status403Forbidden);

        return await _context.Trainers
            .Where(t => t.UserId == _currentUser.UserId)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync()
            ?? throw new AppException("FORBIDDEN", "Only trainers can grade submissions.", StatusCodes.Status403Forbidden);
    }

    /// <summary>Contest grading: an admin, or the trainer who created that contest.</summary>
    private async Task EnsureCanGradeContestAsync(int? contestTrainerId)
    {
        if (_currentUser.Role == "Admin") return;

        var myTrainerId = await CurrentTrainerIdOrThrowAsync();
        if (contestTrainerId != myTrainerId)
            throw new AppException(
                "NOT_CONTEST_OWNER",
                "Only the trainer who created this contest can grade its submissions.",
                StatusCodes.Status403Forbidden);
    }

    // Recomputes every counter affected by a student's submission to a problem
    // changing (submitted, deleted, or graded). "Solved" counts submitted
    // solutions — see SolvedCounters. contestId is the contest of the changed
    // contest submission (null for Problem Bank changes, which never affect
    // contest scores).
    private async Task RecomputeAggregatesAsync(int problemId, int studentId, int? contestId = null)
    {
        await _context.RecomputeProblemSolvedAsync(problemId);

        var student = await _context.Students.FindAsync(studentId);
        if (student != null)
        {
            // Every graded contest submission counts once, in the contest it was made
            // in. The same problem answered in two contests is two separate results.
            student.TotalPoints = await _context.ProblemStudents
                .Where(ps => ps.StudentId == studentId && ps.Score != null)
                .SumAsync(ps => (int?)ps.Score) ?? 0;

            await _context.RecomputeStudentSolvedAsync(studentId);
        }

        if (contestId == null) return;

        // Per-contest leaderboard row: only this contest's submissions count.
        var cs = await _context.ContestStudents
            .FirstOrDefaultAsync(x => x.ContestId == contestId && x.StudentId == studentId);
        if (cs == null) return;

        var contestProblemIds = await _context.Contests
            .Where(c => c.Id == contestId)
            .SelectMany(c => c.Problems.Select(p => p.ID))
            .ToListAsync();

        cs.Score = await _context.ProblemStudents
            .Where(ps => ps.ContestId == contestId &&
                         ps.StudentId == studentId &&
                         contestProblemIds.Contains(ps.ProblemId) &&
                         ps.Score != null)
            .SumAsync(ps => (int?)ps.Score) ?? 0;

        cs.ProblemSolved = await _context.CountContestProblemsSubmittedAsync(studentId, contestId.Value, contestProblemIds);
    }

    private static SubmissionResponseDto MapSubmission(ProblemStudent ps, int problemPoints) => new()
    {
        Id = ps.Id,
        ProblemId = ps.ProblemId,
        StudentId = ps.StudentId,
        ContestId = ps.ContestId,
        StudentName = ps.Student.User.FirstName + " " + ps.Student.User.LastName,
        StudentEmail = ps.Student.User.Email,
        SolutionText = ps.SubmittedSolutionText,
        PhotoUrl = ps.SubmittedSolutionPhotoKey,
        Grade = ps.Score,
        Feedback = ps.Feedback,
        GradedAt = ps.GradedAt,
        SubmittedAt = ps.SubmittedAt,
        ProblemPoints = problemPoints
    };

    public async Task<BankSubmissionResponseDto> SubmitBankSolution(int problemId, SubmitSolutionDto dto)
    {
        var problem = await _context.Problems.FindAsync(problemId);
        if (problem == null || !problem.IsBankProblem || problem.IsDeleted)
            throw new AppException($"Problem with ID {problemId} not found", StatusCodes.Status404NotFound);

        var userId = _currentUser.UserId;
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == userId);

        if (student == null)
        {
            var user = await _context.Users.FindAsync(userId);
            if (user == null || user.RoleID != Role.Student)
                throw new AppException("Only students can submit solutions", StatusCodes.Status403Forbidden);

            student = new Student
            {
                UserId = userId,
                GradeLevel = "",
                City = "",
                SchoolName = "",
                NationalId = "",
                IsAccepted = true
            };
            _context.Students.Add(student);
            await _context.SaveChangesAsync();
        }

        if (string.IsNullOrWhiteSpace(dto.SolutionText) && string.IsNullOrWhiteSpace(dto.PhotoFileKey))
            throw new AppException("You must provide a solution text or a photo", StatusCodes.Status400BadRequest);

        var submission = new ProblemBankSubmission
        {
            ProblemId = problemId,
            StudentId = student.Id,
            SolutionText = dto.SolutionText,
            SolutionPhotoKey = dto.PhotoFileKey,
            SubmittedAt = _time.GetUtcNow().UtcDateTime
        };

        _context.ProblemBankSubmissions.Add(submission);
        await _context.SaveChangesAsync();

        await RecomputeAggregatesAsync(problemId, student.Id);
        await _context.SaveChangesAsync();

        return new BankSubmissionResponseDto
        {
            Id = submission.Id,
            ProblemId = submission.ProblemId,
            StudentId = submission.StudentId,
            SolutionText = submission.SolutionText,
            PhotoUrl = submission.SolutionPhotoKey,
            SubmittedAt = submission.SubmittedAt
        };
    }

    public async Task<IEnumerable<BankSubmissionResponseDto>> GetBankSubmissions(int problemId)
    {
        var problem = await _context.Problems.FirstOrDefaultAsync(p => p.ID == problemId);
        if (problem == null || !problem.IsBankProblem)
            throw new AppException($"Problem with ID {problemId} not found", StatusCodes.Status404NotFound);

        // Drafts are owner-only — never surfaced in a community list, regardless
        // of the caller's role. Owners read their own drafts through the
        // dedicated /{id}/my-drafts and /{id}/bank/my-submissions endpoints.
        var role = _currentUser.Role;
        var isStudent = role == "Student";
        var myStudentId = isStudent
            ? (await _context.Students
                .Where(s => s.UserId == _currentUser.UserId)
                .Select(s => (int?)s.Id)
                .FirstOrDefaultAsync())
            : null;

        var query = _context.ProblemBankSubmissions
            .Where(s => s.ProblemId == problemId)
            .Where(s => s.IsPublished);

        return await query
            .Include(s => s.Student).ThenInclude(st => st.User)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt,
                IsPublished = s.IsPublished,
                IsMine = myStudentId != null && s.StudentId == myStudentId.Value
            })
            .ToListAsync();
    }

    public async Task<IEnumerable<BankSubmissionResponseDto>> GetMyBankSubmissions()
    {
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null)
            return new List<BankSubmissionResponseDto>();

        return await _context.ProblemBankSubmissions
            .Where(s => s.StudentId == student.Id)
            .Include(s => s.Student).ThenInclude(st => st.User)
            .Include(s => s.Problem)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt,
                ProblemTitle = s.Problem.Title,
                ProblemTopic = s.Problem.Topic,
                ProblemStatement = s.Problem.Statement,
                ProblemDifficulty = s.Problem.Difficulty
            })
            .ToListAsync();
    }


    public async Task<IEnumerable<MySolvedProblemSummaryDto>> GetMySolvedProblems()
    {
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null) return new List<MySolvedProblemSummaryDto>();

        var bankRows = await _context.ProblemBankSubmissions
            .Where(s => s.StudentId == student.Id)
            .GroupBy(s => s.ProblemId)
            .Select(g => new
            {
                ProblemId = g.Key,
                Latest = g.Max(s => s.SubmittedAt)
            })
            .ToListAsync();

        var contestRows = await _context.ProblemStudents
            .Where(s => s.StudentId == student.Id)
            .GroupBy(s => s.ProblemId)
            .Select(g => new
            {
                ProblemId = g.Key,
                Latest = g.Max(s => s.SubmittedAt),
                LatestScore = g.OrderByDescending(s => s.SubmittedAt).Select(s => s.Score).FirstOrDefault()
            })
            .ToListAsync();

        var ids = bankRows.Select(b => b.ProblemId)
            .Union(contestRows.Select(c => c.ProblemId))
            .ToList();
        if (ids.Count == 0) return new List<MySolvedProblemSummaryDto>();

        var problems = await _context.Problems
            .Where(p => ids.Contains(p.ID))
            .Select(p => new { p.ID, p.Title, p.Topic, p.Difficulty })
            .ToListAsync();

        var bankMap = bankRows.ToDictionary(b => b.ProblemId);
        var contestMap = contestRows.ToDictionary(c => c.ProblemId);

        return problems
            .Select(p =>
            {
                bankMap.TryGetValue(p.ID, out var b);
                contestMap.TryGetValue(p.ID, out var c);
                DateTime latest;
                if (b != null && c != null) latest = b.Latest > c.Latest ? b.Latest : c.Latest;
                else if (b != null) latest = b.Latest;
                else latest = c!.Latest;
                return new MySolvedProblemSummaryDto
                {
                    ProblemId = p.ID,
                    Title = p.Title,
                    Topic = p.Topic,
                    Difficulty = p.Difficulty,
                    HasBankSubmission = b != null,
                    HasContestSubmission = c != null,
                    LatestContestScore = c?.LatestScore,
                    LatestSubmittedAt = latest
                };
            })
            .OrderByDescending(s => s.LatestSubmittedAt)
            .ToList();
    }

    public async Task<MyProblemSolutionsDto?> GetMyProblemSolutions(int problemId)
    {
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null) return null;

        var problem = await _context.Problems
            .Where(p => p.ID == problemId)
            .Select(p => new { p.ID, p.Title, p.Statement, p.Topic, p.Difficulty })
            .FirstOrDefaultAsync();
        if (problem == null) return null;

        var bank = await _context.ProblemBankSubmissions
            .Where(s => s.StudentId == student.Id && s.ProblemId == problemId)
            .Include(s => s.Student).ThenInclude(st => st.User)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt
            })
            .ToListAsync();

        var contest = await _context.ProblemStudents
            .Where(s => s.StudentId == student.Id && s.ProblemId == problemId)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new SubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                ContestId = s.ContestId,
                ContestTitle = s.Contest.Title,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SubmittedSolutionText,
                PhotoUrl = s.SubmittedSolutionPhotoKey,
                Grade = s.Score,
                Feedback = s.Feedback,
                GradedAt = s.GradedAt,
                SubmittedAt = s.SubmittedAt
            })
            .ToListAsync();

        if (bank.Count == 0 && contest.Count == 0) return null;

        return new MyProblemSolutionsDto
        {
            ProblemId = problem.ID,
            Title = problem.Title,
            Statement = problem.Statement,
            Topic = problem.Topic,
            Difficulty = problem.Difficulty,
            BankSubmissions = bank,
            ContestSubmissions = contest
        };
    }

    public async Task<MyProblemSolutionsDto?> GetAllProblemSolutions(int problemId)
    {
        var problem = await _context.Problems
            .Where(p => p.ID == problemId)
            .Select(p => new { p.ID, p.Title, p.Statement, p.Topic, p.Difficulty })
            .FirstOrDefaultAsync();
        if (problem == null) return null;

        var isStudent = _currentUser.Role == "Student";
        var myStudentId = isStudent
            ? (await _context.Students
                .Where(s => s.UserId == _currentUser.UserId)
                .Select(s => (int?)s.Id)
                .FirstOrDefaultAsync())
            : null;

        // Drafts are owner-only across every role. Both lists below filter
        // strictly to Published; owners read their own drafts via
        // /{id}/my-drafts. myStudentId is kept only to set IsMine on the rows
        // that *do* appear (the owner's own published submissions).
        var bankQ = _context.ProblemBankSubmissions
            .Where(s => s.ProblemId == problemId)
            .Where(s => s.IsPublished);

        var bank = await bankQ
            .Include(s => s.Student).ThenInclude(st => st.User)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt,
                IsPublished = s.IsPublished,
                IsMine = myStudentId != null && s.StudentId == myStudentId.Value
            })
            .ToListAsync();

        var contestQ = _context.ProblemStudents
            .Where(s => s.ProblemId == problemId)
            .Where(s => s.IsPublished);

        var contest = await contestQ
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new SubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                ContestId = s.ContestId,
                ContestTitle = s.Contest.Title,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SubmittedSolutionText,
                PhotoUrl = s.SubmittedSolutionPhotoKey,
                Grade = s.Score,
                Feedback = s.Feedback,
                GradedAt = s.GradedAt,
                SubmittedAt = s.SubmittedAt,
                IsPublished = s.IsPublished,
                IsMine = myStudentId != null && s.StudentId == myStudentId.Value
            })
            .ToListAsync();

        return new MyProblemSolutionsDto
        {
            ProblemId = problem.ID,
            Title = problem.Title,
            Statement = problem.Statement,
            Topic = problem.Topic,
            Difficulty = problem.Difficulty,
            BankSubmissions = bank,
            ContestSubmissions = contest
        };
    }

    // Student Problem Bank: the current student's own submissions (published and
    // hidden) separately from other students' submissions. Other students' rows
    // are only queried when includeOthers is true, and only published ones are
    // returned, so submissions their authors hid never leave the server.
    public async Task<StudentProblemSolutionsDto> GetStudentProblemSolutions(int problemId, bool includeOthers)
    {
        var studentId = await _context.Students
            .Where(s => s.UserId == _currentUser.UserId)
            .Select(s => (int?)s.Id)
            .FirstOrDefaultAsync();
        if (studentId == null)
            throw new AppException("Only students can view problem bank solutions", StatusCodes.Status403Forbidden);

        // Same visibility rule as GetById for students: unpublished problems don't exist for them.
        var problemVisible = await _context.Problems.AnyAsync(p => p.ID == problemId && p.IsPublished && !p.IsDeleted);
        if (!problemVisible)
            throw new AppException($"Problem with ID {problemId} not found", StatusCodes.Status404NotFound);

        var me = studentId.Value;
        var result = new StudentProblemSolutionsDto
        {
            ProblemId = problemId,
            Mine = new SubmissionListsDto
            {
                BankSubmissions = await ProjectBankSubmissions(
                    _context.ProblemBankSubmissions.Where(s => s.ProblemId == problemId && s.StudentId == me),
                    isMine: true),
                ContestSubmissions = await ProjectContestSubmissions(
                    _context.ProblemStudents.Where(s => s.ProblemId == problemId && s.StudentId == me),
                    isMine: true),
            },
        };

        if (includeOthers)
        {
            result.Others = new SubmissionListsDto
            {
                BankSubmissions = await ProjectBankSubmissions(
                    _context.ProblemBankSubmissions.Where(s => s.ProblemId == problemId && s.StudentId != me && s.IsPublished),
                    isMine: false),
                ContestSubmissions = await ProjectContestSubmissions(
                    _context.ProblemStudents.Where(s => s.ProblemId == problemId && s.StudentId != me && s.IsPublished),
                    isMine: false),
            };
        }

        return result;
    }

    // Other students' contact details and trainer feedback are not shared with peers.
    private static Task<List<BankSubmissionResponseDto>> ProjectBankSubmissions(
        IQueryable<ProblemBankSubmission> query, bool isMine) =>
        query
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = isMine ? s.Student.User.Email : null,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt,
                IsPublished = s.IsPublished,
                IsMine = isMine
            })
            .ToListAsync();

    private static Task<List<SubmissionResponseDto>> ProjectContestSubmissions(
        IQueryable<ProblemStudent> query, bool isMine) =>
        query
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new SubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                ContestId = s.ContestId,
                ContestTitle = s.Contest.Title,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = isMine ? s.Student.User.Email : null,
                SolutionText = s.SubmittedSolutionText,
                PhotoUrl = s.SubmittedSolutionPhotoKey,
                Grade = s.Score,
                Feedback = isMine ? s.Feedback : null,
                GradedAt = s.GradedAt,
                SubmittedAt = s.SubmittedAt,
                IsPublished = s.IsPublished,
                IsMine = isMine
            })
            .ToListAsync();

    // Returns the current student's own DRAFT submissions for a problem
    // (bank + contest). Strict studentId scope — never returns another
    // student's rows even if the URL is guessed. Trainers/admins shouldn't
    // call this; the controller gates on the Student role.
    public async Task<MyProblemSolutionsDto?> GetMyDraftsForProblem(int problemId)
    {
        var student = await _context.Students
            .FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null) return null;

        var problem = await _context.Problems
            .Where(p => p.ID == problemId)
            .Select(p => new { p.ID, p.Title, p.Statement, p.Topic, p.Difficulty })
            .FirstOrDefaultAsync();
        if (problem == null) return null;

        var bank = await _context.ProblemBankSubmissions
            .Where(s => s.ProblemId == problemId && s.StudentId == student.Id && !s.IsPublished)
            .Include(s => s.Student).ThenInclude(st => st.User)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt,
                IsPublished = false,
                IsMine = true
            })
            .ToListAsync();

        var contest = await _context.ProblemStudents
            .Where(s => s.ProblemId == problemId && s.StudentId == student.Id && !s.IsPublished)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new SubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                ContestId = s.ContestId,
                ContestTitle = s.Contest.Title,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SubmittedSolutionText,
                PhotoUrl = s.SubmittedSolutionPhotoKey,
                Grade = s.Score,
                Feedback = s.Feedback,
                GradedAt = s.GradedAt,
                SubmittedAt = s.SubmittedAt,
                IsPublished = false,
                IsMine = true
            })
            .ToListAsync();

        return new MyProblemSolutionsDto
        {
            ProblemId = problem.ID,
            Title = problem.Title,
            Statement = problem.Statement,
            Topic = problem.Topic,
            Difficulty = problem.Difficulty,
            BankSubmissions = bank,
            ContestSubmissions = contest
        };
    }

    public async Task<IEnumerable<BankSubmissionResponseDto>> GetMyBankSubmissionsForProblem(int problemId)
    {
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null)
            return new List<BankSubmissionResponseDto>();

        return await _context.ProblemBankSubmissions
            .Where(s => s.StudentId == student.Id && s.ProblemId == problemId)
            .Include(s => s.Student).ThenInclude(st => st.User)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = s.Student.User.Email,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt
            })
            .ToListAsync();
    }

    // ── Submission management (delete + visibility toggle) ────────────────
    // All four methods enforce ownership: the StudentId on the row must match
    // the current student. Trainers/admins are not allowed through these
    // endpoints; they have separate moderator tooling.

    private async Task<int> CurrentStudentIdOrThrowAsync()
    {
        var student = await _context.Students
            .FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null)
            throw new AppException("Only students can manage their own submissions", StatusCodes.Status403Forbidden);
        return student.Id;
    }

    public async Task DeleteBankSubmission(int submissionId)
    {
        var myStudentId = await CurrentStudentIdOrThrowAsync();
        var submission = await _context.ProblemBankSubmissions
            .FirstOrDefaultAsync(s => s.Id == submissionId);
        if (submission == null)
            throw new AppException($"Submission {submissionId} not found", StatusCodes.Status404NotFound);
        if (submission.StudentId != myStudentId)
            throw new AppException("You can only delete your own submissions", StatusCodes.Status403Forbidden);

        _context.ProblemBankSubmissions.Remove(submission);
        await _context.SaveChangesAsync();

        await RecomputeAggregatesAsync(submission.ProblemId, submission.StudentId);
        await _context.SaveChangesAsync();
    }

    public async Task SetBankSubmissionVisibility(int submissionId, bool isPublished)
    {
        var myStudentId = await CurrentStudentIdOrThrowAsync();
        var submission = await _context.ProblemBankSubmissions
            .FirstOrDefaultAsync(s => s.Id == submissionId);
        if (submission == null)
            throw new AppException($"Submission {submissionId} not found", StatusCodes.Status404NotFound);
        if (submission.StudentId != myStudentId)
            throw new AppException("You can only change your own submissions", StatusCodes.Status403Forbidden);

        submission.IsPublished = isPublished;
        await _context.SaveChangesAsync();
    }

    public async Task DeleteContestSubmission(int submissionId)
    {
        var myStudentId = await CurrentStudentIdOrThrowAsync();
        var submission = await _context.ProblemStudents
            .FirstOrDefaultAsync(s => s.Id == submissionId);
        if (submission == null)
            throw new AppException($"Submission {submissionId} not found", StatusCodes.Status404NotFound);
        if (submission.StudentId != myStudentId)
            throw new AppException("You can only delete your own submissions", StatusCodes.Status403Forbidden);

        // Deleting and resubmitting would be a way around the "no edits after grading" rule.
        EnsureNotGraded(submission);

        // Same window as submitting: a contest submission can only be withdrawn while
        // the contest is running (and not cancelled), not after it has ended.
        await EnsureCanSubmitToContestAsync(submission.ContestId, submission.ProblemId, myStudentId);

        _context.ProblemStudents.Remove(submission);
        await _context.SaveChangesAsync();

        await RecomputeAggregatesAsync(submission.ProblemId, submission.StudentId, submission.ContestId);
        await _context.SaveChangesAsync();
    }

    public async Task SetContestSubmissionVisibility(int submissionId, bool isPublished)
    {
        var myStudentId = await CurrentStudentIdOrThrowAsync();
        var submission = await _context.ProblemStudents
            .FirstOrDefaultAsync(s => s.Id == submissionId);
        if (submission == null)
            throw new AppException($"Submission {submissionId} not found", StatusCodes.Status404NotFound);
        if (submission.StudentId != myStudentId)
            throw new AppException("You can only change your own submissions", StatusCodes.Status403Forbidden);

        submission.IsPublished = isPublished;
        await _context.SaveChangesAsync();
    }
}