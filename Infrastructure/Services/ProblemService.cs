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

namespace MIO.Infrastructure.Services;

public class ProblemService : IProblemServices
{
    private readonly AppDbContext _context;
    private readonly ICurrentUserService _currentUser;
    
    private readonly TimeProvider _time;
    private readonly ProblemAccessService _access;
    private readonly ContestAccessService _contests;
    private readonly SystemSettingsService _settings;
    private readonly MIO.Infrastructure.Media.MediaService _media;
    private readonly StudentStatistics _stats;

    public ProblemService(AppDbContext context, ICurrentUserService currentUser, TimeProvider timeProvider,
                          ProblemAccessService access, ContestAccessService contests, SystemSettingsService settings,
                          MIO.Infrastructure.Media.MediaService media, StudentStatistics stats)
    {
        _media = media;
        _stats = stats;
        _context = context;
        _currentUser = currentUser;
        _time = timeProvider;
        _access = access;
        _contests = contests;
        _settings = settings;
    }

    internal static List<ProblemExampleDto>? DeserializeExamples(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<ProblemExampleDto>>(json); }
        catch { return null; }
    }

    public const int MaxSerializedExamplesLength = 20_000;

    private static string? SerializeExamples(List<ProblemExampleDto>? examples)
    {
        if (examples == null || examples.Count == 0) return null;
        var json = JsonSerializer.Serialize(examples);
        if (json.Length > MaxSerializedExamplesLength)
            throw new AppException(
                "EXAMPLES_TOO_LONG",
                $"The examples are too long (at most {MaxSerializedExamplesLength} characters in total).",
                StatusCodes.Status400BadRequest);
        return json;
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

        var bankCounts = _context.ProblemBankSubmissions.GroupBy(s => s.ProblemId).Select(g => new { ProblemId = g.Key, N = g.Count() });
        var contestCounts = _context.ProblemStudents.GroupBy(s => s.ProblemId).Select(g => new { ProblemId = g.Key, N = g.Count() });
        var commentCounts = _context.ProblemComments.GroupBy(c => c.ProblemId).Select(g => new { ProblemId = g.Key, N = g.Count() });

        var rows = await (
            from p in query
            join b in bankCounts on p.ID equals b.ProblemId into bj
            from b in bj.DefaultIfEmpty()
            join s in contestCounts on p.ID equals s.ProblemId into sj
            from s in sj.DefaultIfEmpty()
            join c in commentCounts on p.ID equals c.ProblemId into cj
            from c in cj.DefaultIfEmpty()
            select new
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
            p.OriginProblemId,
            p.VersionNumber,
            PublisherName = p.Trainer != null ? p.Trainer!.User.FirstName + " " + p.Trainer!.User.LastName : null,
            CanModify = isAdmin || (myTrainerId != null && p.TrainerID == myTrainerId),
            Points = p.Points,
            SolvedCount = p.SolvedCount,
            SubmissionCount = ((int?)b.N ?? 0) + ((int?)s.N ?? 0),
            CommentCount = (int?)c.N ?? 0
        }).ToListAsync();

        var protectedIds = await _access.ProtectedAmongAsync(rows.Select(r => r.ID).ToList());
        var restrictedIds = await _access.BankRestrictedProblemIdsAsync();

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
            CommentCount = r.CommentCount,
            OriginProblemId = r.OriginProblemId,
            VersionNumber = r.VersionNumber,
            IsProtected = protectedIds.Contains(r.ID),
            BankRestricted = restrictedIds.Contains(r.ID)
        });
    }

    public async Task<ProblemResponseDTO> GetById(int id)
    {
        var p = await _context.Problems
            .Include(x => x.Trainer).ThenInclude(t => t!.User)
            .FirstOrDefaultAsync(x => x.ID == id);

        if (p == null || !await _access.CanViewAsync(p))
            throw ProblemAccessService.NotFound(id);

        var myTrainerId = await _access.CurrentTrainerIdAsync();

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
            CanModify = _access.IsAdmin || (myTrainerId != null && p.TrainerID == myTrainerId),
            PhotoUrl = string.IsNullOrEmpty(p.PhotoFileKey) ? null : p.PhotoFileKey,
            Points = p.Points,
            SolvedCount = p.SolvedCount,
            OriginProblemId = p.OriginProblemId,
            VersionNumber = p.VersionNumber,
            IsProtected = await _access.IsProtectedAsync(p.ID),
            BankRestricted = await _access.IsBankRestrictedAsync(p.ID)
        };
    }

    public async Task<int> Create(CreateProblemDto dto)
    {
       var examplesJson = SerializeExamples(dto.Examples);
       var userID=_currentUser.UserId;
       var isAdmin = _currentUser.Role == "Admin";
       var trainer=await _context.Trainers.FirstOrDefaultAsync(t => t.UserId == userID);

        if (trainer == null && !isAdmin)
        {
            if (_currentUser.Role == "Trainer")
            {
                throw AccountAccess.IncompleteAccount();
            }
            else
            {
                throw new AppException(
                    "Invalid TrainerID. Trainer does not exist.",
                    StatusCodes.Status404NotFound);
            }
        }


        await using var transaction = await _media.BeginOwnerWriteAsync(_currentUser.UserId);

        var photoFileKey = await _media.ResolveAsync(dto.PhotoFileKey, null,
            MIO.Core.Entities.MediaAttachKind.Problem, _currentUser.UserId);

        var now = _time.GetUtcNow().UtcDateTime;
        var problem = new Problem
        {
            Title = dto.Title,
            Statement = dto.Statement ?? "",
            Constraints = dto.Constraints,
            Examples = examplesJson,
            Difficulty = dto.Difficulty,
            Topic = dto.Topic,
            PhotoFileKey = photoFileKey,
            TrainerID = trainer?.Id,
            Points = dto.Points,
            IsBankVisible = dto.IsBankVisible,
            IsPublished = dto.IsPublished!.Value,
            IsBankProblem = dto.IsBankProblem,
            CreatedAt = now,
            UpdatedAt = now
        };

        _context.Problems.Add(problem);
        await _context.SaveChangesAsync();
        if (transaction != null) await transaction.CommitAsync();

        return problem.ID;
    }

    public async Task<bool> Update(int id, UpdateProblemDto dto)
    {
        var examplesJson = SerializeExamples(dto.Examples);
        var problem = await _context.Problems.FindAsync(id);

        if (problem == null || problem.IsDeleted)
        {
            throw new AppException(
                $"Problem with ID {id} not found",
                StatusCodes.Status404NotFound);
        }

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

        if (await _access.IsProtectedAsync(id))
            throw ProblemAccessService.Protected();

        if (dto.Points != problem.Points &&
            await _context.ProblemStudents.AnyAsync(s => s.ProblemId == id && s.GradedAt != null))
            throw new AppException(
                "POINTS_LOCKED",
                "The points of this problem cannot be changed because a submission has already been graded.",
                StatusCodes.Status409Conflict);

        problem.PhotoFileKey = await _media.ResolveAsync(dto.PhotoFileKey, problem.PhotoFileKey,
            MIO.Core.Entities.MediaAttachKind.Problem, _currentUser.UserId);

        problem.Title = dto.Title;
        problem.Statement = dto.Statement ?? problem.Statement;
        problem.Constraints = dto.Constraints;
        problem.Examples = examplesJson;
        problem.Difficulty = dto.Difficulty;
        problem.Topic = dto.Topic;
        problem.Points = dto.Points;
        problem.IsPublished = dto.IsPublished!.Value;
        problem.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<ProblemVersionDto> CreateVersion(int id)
    {
        var source = await _context.Problems.AsNoTracking().FirstOrDefaultAsync(p => p.ID == id);
        if (source == null || !await _access.CanViewAsync(source))
            throw ProblemAccessService.NotFound(id);

        var myTrainerId = await _access.CurrentTrainerIdAsync();
        if (!_access.IsAdmin && (myTrainerId == null || source.TrainerID != myTrainerId))
            throw new AppException(
                "FORBIDDEN",
                "You can only create a new version of problems you created.",
                StatusCodes.Status403Forbidden);

        if (!await _access.IsProtectedAsync(id))
            throw new AppException(
                "PROBLEM_NOT_PROTECTED",
                "This problem is not used by a contest, so it can be edited directly.",
                StatusCodes.Status409Conflict);

        var rootId = source.OriginProblemId ?? source.ID;

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var resource = $"pmo:problem-lineage:{rootId}";
        await _context.Database.ExecuteSqlInterpolatedAsync($@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
IF @result < 0 THROW 51000, 'Could not acquire the problem lineage lock.', 1;");

        var latest = await _context.Problems
            .Where(p => p.ID == rootId || p.OriginProblemId == rootId)
            .MaxAsync(p => p.VersionNumber);

        var versionNow = _time.GetUtcNow().UtcDateTime;
        var version = new Problem
        {
            Title = source.Title,
            Statement = source.Statement,
            Constraints = source.Constraints,
            Examples = source.Examples,
            Difficulty = source.Difficulty,
            Topic = source.Topic,
            PhotoFileKey = source.PhotoFileKey,
            Points = source.Points,
            TrainerID = source.TrainerID,
            IsBankProblem = source.IsBankProblem,
            IsBankVisible = source.IsBankVisible,
            IsPublished = false,
            OriginProblemId = rootId,
            VersionNumber = latest + 1,
            CreatedAt = versionNow,
            UpdatedAt = versionNow
        };

        _context.Problems.Add(version);
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        return new ProblemVersionDto
        {
            Id = version.ID,
            SourceProblemId = source.ID,
            OriginProblemId = rootId,
            VersionNumber = version.VersionNumber,
            IsPublished = version.IsPublished
        };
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

        await using var transaction = await _context.Database.BeginTransactionAsync();
        await _stats.LockAsync([], [id]);

        var hasSubmissions =
            await _context.ProblemStudents.AnyAsync(s => s.ProblemId == id) ||
            await _context.ProblemBankSubmissions.AnyAsync(s => s.ProblemId == id);

        var mustBeKept = hasSubmissions ||
                         await _access.IsProtectedAsync(id) ||
                         await _context.Problems.AnyAsync(p => p.OriginProblemId == id);
        if (mustBeKept)
        {
            problem.IsDeleted = true;
            problem.DeletedAt = _time.GetUtcNow().UtcDateTime;
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return true;
        }

        _context.Problems.Remove(problem);
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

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

            throw AccountAccess.IncompleteAccount();
        }

        if (dto.ContestId is not > 0)
            throw new AppException(
                "CONTEST_REQUIRED",
                "Specify the contest this solution is submitted for.",
                StatusCodes.Status400BadRequest);
        var contestId = dto.ContestId.Value;

        if (string.IsNullOrWhiteSpace(dto.SolutionText) && string.IsNullOrWhiteSpace(dto.PhotoFileKey))
            throw new AppException("You must provide a solution text or a photo", StatusCodes.Status400BadRequest);

        ProblemStudent? submission;

        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            await _contests.AcquireParticipationLockAsync(student.Id, exclusive: false);
            await _media.BeginOwnerWriteAsync(_currentUser.UserId);
            await _stats.LockContestAsync(contestId, exclusive: false);
            await _stats.LockAsync([student.Id], [problemId]);
            await EnsureCanSubmitToContestAsync(contestId, problemId, student.Id);

            submission = await _context.ProblemStudents
                .FirstOrDefaultAsync(ps => ps.ContestId == contestId && ps.ProblemId == problemId && ps.StudentId == student.Id);

            var photoKey = await _media.ResolveAsync(dto.PhotoFileKey, submission?.SubmittedSolutionPhotoKey,
                MIO.Core.Entities.MediaAttachKind.ContestSolution, _currentUser.UserId);

            if (submission != null)
            {
                EnsureNotGraded(submission);
                submission.SubmittedSolutionText = dto.SolutionText;
                submission.SubmittedSolutionPhotoKey = photoKey;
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
                    SubmittedSolutionPhotoKey = photoKey,
                    SubmittedAt = _time.GetUtcNow().UtcDateTime
                };
                _context.ProblemStudents.Add(submission);
            }
            await _context.SaveChangesAsync();
            await _stats.RecomputeAsync([student.Id], [problemId]);
            await transaction.CommitAsync();
        }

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

        var query = _context.ProblemStudents.Where(ps => ps.ProblemId == problemId);

        if (contestId != null)
        {
            var contest = await _context.Contests
                .Where(c => c.Id == contestId && !c.IsDeleted)
                .Select(c => new { c.Id, c.TrainerId })
                .FirstOrDefaultAsync()
                ?? throw new AppException("CONTEST_NOT_FOUND", $"Contest with ID {contestId} not found", StatusCodes.Status404NotFound);
            await EnsureCanGradeContestAsync(contest.Id, contest.TrainerId);
            query = query.Where(ps => ps.ContestId == contestId);
        }
        else if (_currentUser.Role != "Admin")
        {
            var myTrainerId = await CurrentTrainerIdOrThrowAsync();
            var gradesAContest = await _context.Contests
                .AnyAsync(c => !c.IsDeleted && c.Problems.Any(p => p.ID == problemId) &&
                               (c.TrainerId == myTrainerId ||
                                _context.GroupContests.Any(gc => gc.ContestId == c.Id && gc.Group.TrainerId == myTrainerId)));
            if (!gradesAContest)
                throw NotAllowedToGrade();
            query = query.Where(ps =>
                ps.Contest.TrainerId == myTrainerId ||
                _context.GroupContests.Any(gc => gc.ContestId == ps.ContestId && gc.Group.TrainerId == myTrainerId));
        }

        return HideContactFromTrainers(await query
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
            .ToListAsync());
    }

    private List<SubmissionResponseDto> HideContactFromTrainers(List<SubmissionResponseDto> rows)
    {
        if (_access.IsTrainer)
            foreach (var row in rows) row.StudentEmail = null;
        return rows;
    }

    private List<BankSubmissionResponseDto> HideContactFromTrainers(List<BankSubmissionResponseDto> rows)
    {
        if (_access.IsTrainer)
            foreach (var row in rows) row.StudentEmail = null;
        return rows;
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

        var contest = await _context.Contests
            .Where(c => c.Id == submission.ContestId && !c.IsDeleted)
            .Select(c => new { c.TrainerId, c.EndAt, c.Status })
            .FirstOrDefaultAsync()
            ?? throw new AppException(
                "CONTEST_NOT_FOUND",
                "The contest this submission belongs to no longer exists or was archived.",
                StatusCodes.Status404NotFound);

        await EnsureCanGradeContestAsync(submission.ContestId, contest.TrainerId);
        EnsureGradableNow(contest.Status, contest.EndAt);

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

        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            await _stats.LockContestAsync(submission.ContestId, exclusive: false);
            await _stats.LockAsync([submission.StudentId], []);

            await _context.Entry(submission).ReloadAsync();
            if (_context.Entry(submission).State == EntityState.Detached)
                throw new AppException($"Submission with ID {submissionId} not found", StatusCodes.Status404NotFound);
            var current = await _context.Contests
                .Where(c => c.Id == submission.ContestId && !c.IsDeleted)
                .Select(c => new { c.EndAt, c.Status })
                .FirstOrDefaultAsync()
                ?? throw new AppException(
                    "CONTEST_NOT_FOUND",
                    "The contest this submission belongs to no longer exists or was archived.",
                    StatusCodes.Status404NotFound);
            EnsureGradableNow(current.Status, current.EndAt);

            submission.Score = dto.Grade.Value;
            submission.Feedback = dto.Feedback;
            submission.GradedAt = _time.GetUtcNow().UtcDateTime;
            await _context.SaveChangesAsync();

            await _stats.RecomputeStudentsAsync([submission.StudentId]);
            await transaction.CommitAsync();
        }

        return HideContactFromTrainers([MapSubmission(submission, problem.Points)])[0];
    }

    private void EnsureGradableNow(ContestStatus storedStatus, DateTime endAt)
    {
        if (ContestLifecycle.IsCancelled(storedStatus))
            throw new AppException(
                "CONTEST_CANCELLED",
                "This contest was cancelled; its submissions cannot be graded.",
                StatusCodes.Status409Conflict);

        if (!ContestLifecycle.HasEnded(endAt, _time.GetUtcNow().UtcDateTime))
            throw new AppException(
                "CONTEST_NOT_ENDED",
                "You can grade submissions only after the contest has ended.",
                StatusCodes.Status403Forbidden);
    }

    public async Task<IEnumerable<SubmissionResponseDto>> GetMySubmissions()
    {
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null)
            return new List<SubmissionResponseDto>();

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

        if (!await _contests.IsEligibleAsync(contestId, studentId))
            throw new AppException(
                "NOT_CONTEST_PARTICIPANT",
                "You are not a participant in this contest.",
                StatusCodes.Status403Forbidden);

        if (ContestLifecycle.IsCancelled(contest.Status))
            throw new AppException(
                "CONTEST_CANCELLED",
                "This contest has been cancelled; submissions are closed.",
                StatusCodes.Status409Conflict);

        if (!ContestLifecycle.HasStarted(contest.StartAt, now))
            throw new AppException(
                "CONTEST_NOT_STARTED",
                "The contest has not started yet; submissions open when it starts.",
                StatusCodes.Status409Conflict);

        if (ContestLifecycle.HasEnded(contest.EndAt, now))
            throw new AppException(
                "CONTEST_ENDED",
                "The contest has ended; submissions are closed.",
                StatusCodes.Status409Conflict);
    }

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

    private async Task EnsureCanGradeContestAsync(int contestId, int? contestTrainerId)
    {
        if (!await _contests.CanGradeAsync(contestId, contestTrainerId))
            throw NotAllowedToGrade();
    }

    private static AppException NotAllowedToGrade() =>
        new("NOT_CONTEST_OWNER",
            "Only an admin, the contest's creator or the trainer of its group can grade its submissions.",
            StatusCodes.Status403Forbidden);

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
        if (problem == null || !problem.IsBankProblem || !await _access.CanViewAsync(problem))
            throw ProblemAccessService.NotFound(problemId);

        await _access.EnsureBankNotRestrictedAsync(problemId);

        var userId = _currentUser.UserId;
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == userId);

        if (student == null)
        {
            var user = await _context.Users.FindAsync(userId);
            if (user == null || user.RoleID != Role.Student)
                throw new AppException("Only students can submit solutions", StatusCodes.Status403Forbidden);

            throw AccountAccess.IncompleteAccount();
        }

        if (string.IsNullOrWhiteSpace(dto.SolutionText) && string.IsNullOrWhiteSpace(dto.PhotoFileKey))
            throw new AppException("You must provide a solution text or a photo", StatusCodes.Status400BadRequest);

        var submission = new ProblemBankSubmission
        {
            ProblemId = problemId,
            StudentId = student.Id,
            SolutionText = dto.SolutionText,
            SubmittedAt = _time.GetUtcNow().UtcDateTime,
            IsPublished = dto.SaveAsDraft != true
        };

        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            await LockBankSubmissionsAsync(student.Id, problemId);
            await _media.BeginOwnerWriteAsync(_currentUser.UserId);
            await _stats.LockAsync([student.Id], [problemId]);

            if (!await _context.Problems.AnyAsync(p => p.ID == problemId && !p.IsDeleted))
                throw ProblemAccessService.NotFound(problemId);

            var limit = await _settings.GetBankSubmissionLimitAsync();
            var used = await CountBankSubmissionsAsync(student.Id, problemId);
            if (used >= limit)
                throw BankSubmissionLimitReached(limit, used);

            submission.SolutionPhotoKey = await _media.ResolveAsync(dto.PhotoFileKey, null,
                MIO.Core.Entities.MediaAttachKind.BankSolution, _currentUser.UserId);
            _context.ProblemBankSubmissions.Add(submission);
            await _context.SaveChangesAsync();
            if (submission.IsPublished)
                await _stats.RecomputeAsync([student.Id], [problemId]);
            await transaction.CommitAsync();
        }

        return new BankSubmissionResponseDto
        {
            Id = submission.Id,
            ProblemId = submission.ProblemId,
            StudentId = submission.StudentId,
            SolutionText = submission.SolutionText,
            PhotoUrl = submission.SolutionPhotoKey,
            SubmittedAt = submission.SubmittedAt,
            IsPublished = submission.IsPublished,
            IsMine = true
        };
    }

    public async Task<IEnumerable<BankSubmissionResponseDto>> GetBankSubmissions(int problemId)
    {
        var problem = await _access.GetViewableAsync(problemId);
        if (!problem.IsBankProblem)
            throw ProblemAccessService.NotFound(problemId);
        await _access.EnsureBankNotRestrictedAsync(problemId);

        var isStudent = _access.IsStudent;
        var myStudentId = await _access.CurrentStudentIdAsync();

        return HideContactFromTrainers(await _context.ProblemBankSubmissions
            .Where(s => s.ProblemId == problemId)
            .Where(s => s.IsPublished)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = !isStudent || (myStudentId != null && s.StudentId == myStudentId)
                    ? s.Student.User.Email
                    : null,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt,
                IsPublished = s.IsPublished,
                IsMine = myStudentId != null && s.StudentId == myStudentId
            })
            .ToListAsync());
    }

    public async Task<IEnumerable<BankSubmissionResponseDto>> GetMyBankSubmissions()
    {
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null)
            return new List<BankSubmissionResponseDto>();

        var restricted = await _access.BankRestrictedProblemIdsAsync();

        return await _context.ProblemBankSubmissions
            .Where(s => s.StudentId == student.Id && !restricted.Contains(s.ProblemId))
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

        var restricted = await _access.BankRestrictedProblemIdsAsync();

        var bankRows = await StudentStatistics.QualifyingBank(_context)
            .Where(s => s.StudentId == student.Id && !restricted.Contains(s.ProblemId))
            .GroupBy(s => s.ProblemId)
            .Select(g => new
            {
                ProblemId = g.Key,
                Latest = g.Max(s => s.SubmittedAt)
            })
            .ToListAsync();

        var contestRows = await StudentStatistics.QualifyingContest(_context)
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

        var bankRestricted = await _access.IsBankRestrictedAsync(problemId);

        var bank = await _context.ProblemBankSubmissions
            .Where(s => !bankRestricted && s.StudentId == student.Id && s.ProblemId == problemId)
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

        if (bank.Count == 0 && contest.Count == 0 && !bankRestricted) return null;

        return new MyProblemSolutionsDto
        {
            ProblemId = problem.ID,
            Title = problem.Title,
            Statement = problem.Statement,
            Topic = problem.Topic,
            Difficulty = problem.Difficulty,
            BankSubmissions = bank,
            ContestSubmissions = contest,
            BankRestricted = bankRestricted
        };
    }

    public async Task<MyProblemSolutionsDto?> GetAllProblemSolutions(int problemId)
    {
        var problem = await _context.Problems.AsNoTracking().FirstOrDefaultAsync(p => p.ID == problemId);
        if (problem == null) return null;

        var isStudent = _access.IsStudent;
        var isAdmin = _access.IsAdmin;
        var myStudentId = await _access.CurrentStudentIdAsync();
        var myTrainerId = await _access.CurrentTrainerIdAsync();

        var canView = await _access.CanViewAsync(problem);
        var ownHistory = myStudentId != null &&
                         await _access.StudentHasOwnSubmissionAsync(problemId, myStudentId.Value);
        if (!canView && !ownHistory) return null;

        var bankRestricted = await _access.IsBankRestrictedAsync(problemId);

        var bank = await _context.ProblemBankSubmissions
            .Where(s => !bankRestricted && s.ProblemId == problemId && s.IsPublished)
            .Where(s => canView || s.StudentId == myStudentId)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new BankSubmissionResponseDto
            {
                Id = s.Id,
                ProblemId = s.ProblemId,
                StudentId = s.StudentId,
                StudentName = s.Student.User.FirstName + " " + s.Student.User.LastName,
                StudentEmail = !isStudent || (myStudentId != null && s.StudentId == myStudentId)
                    ? s.Student.User.Email
                    : null,
                SolutionText = s.SolutionText,
                PhotoUrl = s.SolutionPhotoKey,
                SubmittedAt = s.SubmittedAt,
                IsPublished = s.IsPublished,
                IsMine = myStudentId != null && s.StudentId == myStudentId
            })
            .ToListAsync();

        var contestQ = _context.ProblemStudents
            .Where(s => s.ProblemId == problemId)
            .Where(s => s.IsPublished);

        if (isStudent)
            contestQ = contestQ.Where(s => s.StudentId == myStudentId);
        else if (!isAdmin)
            contestQ = contestQ.Where(s =>
                myTrainerId != null &&
                (s.Contest.TrainerId == myTrainerId ||
                 _context.GroupContests.Any(gc => gc.ContestId == s.ContestId && gc.Group.TrainerId == myTrainerId)));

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
                IsMine = myStudentId != null && s.StudentId == myStudentId
            })
            .ToListAsync();

        return new MyProblemSolutionsDto
        {
            ProblemId = problem.ID,
            Title = problem.Title,
            Statement = problem.Statement,
            Topic = problem.Topic,
            Difficulty = problem.Difficulty,
            BankSubmissions = HideContactFromTrainers(bank),
            ContestSubmissions = HideContactFromTrainers(contest),
            BankRestricted = bankRestricted
        };
    }

    public async Task<StudentProblemSolutionsDto> GetStudentProblemSolutions(int problemId, bool includeOthers)
    {
        var studentId = await _access.CurrentStudentIdAsync();
        if (studentId == null)
            throw new AppException("Only students can view problem bank solutions", StatusCodes.Status403Forbidden);

        var problem = await _access.GetViewableAsync(problemId);

        var bankRestricted = await _access.IsBankRestrictedAsync(problemId);

        var me = studentId.Value;
        var result = new StudentProblemSolutionsDto
        {
            ProblemId = problemId,
            BankRestricted = bankRestricted,
            Mine = new SubmissionListsDto
            {
                BankSubmissions = await ProjectBankSubmissions(
                    _context.ProblemBankSubmissions.Where(s => !bankRestricted && s.ProblemId == problemId && s.StudentId == me),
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
                BankSubmissions = problem.IsBankProblem && !bankRestricted
                    ? await ProjectBankSubmissions(
                        _context.ProblemBankSubmissions.Where(s => s.ProblemId == problemId && s.StudentId != me && s.IsPublished),
                        isMine: false)
                    : new List<BankSubmissionResponseDto>(),
                ContestSubmissions = new List<SubmissionResponseDto>(),
            };
        }

        return result;
    }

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

    public async Task<MyProblemSolutionsDto?> GetMyDraftsForProblem(int problemId)
    {
        var student = await _context.Students
            .FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null) return null;

        var problem = await _context.Problems.AsNoTracking().FirstOrDefaultAsync(p => p.ID == problemId);
        if (problem == null) return null;

        if (!await _access.CanViewAsync(problem) &&
            !await _access.StudentHasOwnSubmissionAsync(problemId, student.Id))
            return null;

        var bankRestricted = await _access.IsBankRestrictedAsync(problemId);

        var bank = await _context.ProblemBankSubmissions
            .Where(s => !bankRestricted && s.ProblemId == problemId && s.StudentId == student.Id && !s.IsPublished)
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
            ContestSubmissions = contest,
            BankRestricted = bankRestricted
        };
    }

    public async Task<IEnumerable<BankSubmissionResponseDto>> GetMyBankSubmissionsForProblem(int problemId)
    {
        var student = await _context.Students.FirstOrDefaultAsync(s => s.UserId == _currentUser.UserId);
        if (student == null)
            return new List<BankSubmissionResponseDto>();

        await _access.EnsureBankNotRestrictedAsync(problemId);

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
        await _access.EnsureBankNotRestrictedAsync(submission.ProblemId);

        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            await LockBankSubmissionsAsync(submission.StudentId, submission.ProblemId);
            await _stats.LockAsync([submission.StudentId], [submission.ProblemId]);
            await _context.Entry(submission).ReloadAsync();
            if (_context.Entry(submission).State == EntityState.Detached)
                throw new AppException($"Submission {submissionId} not found", StatusCodes.Status404NotFound);

            var wasPublished = submission.IsPublished;
            _context.ProblemBankSubmissions.Remove(submission);
            await _context.SaveChangesAsync();
            if (wasPublished)
                await _stats.RecomputeAsync([submission.StudentId], [submission.ProblemId]);
            await transaction.CommitAsync();
        }
    }

    public async Task<BankSubmissionLimitDto> GetBankSubmissionLimit(int problemId)
    {
        var problem = await _context.Problems.FindAsync(problemId);
        if (problem == null || !problem.IsBankProblem || !await _access.CanViewAsync(problem))
            throw ProblemAccessService.NotFound(problemId);
        await _access.EnsureBankNotRestrictedAsync(problemId);

        var studentId = await CurrentStudentIdOrThrowAsync();
        var limit = await _settings.GetBankSubmissionLimitAsync();
        var used = await CountBankSubmissionsAsync(studentId, problemId);
        return new BankSubmissionLimitDto
        {
            ProblemId = problemId,
            Limit = limit,
            Used = used,
            Remaining = Math.Max(0, limit - used)
        };
    }

    private Task<int> CountBankSubmissionsAsync(int studentId, int problemId) =>
        _context.ProblemBankSubmissions.CountAsync(s => s.StudentId == studentId && s.ProblemId == problemId);

    private async Task LockBankSubmissionsAsync(int studentId, int problemId)
    {
        var resource = $"pmo:bank-submissions:{studentId}:{problemId}";
        await _context.Database.ExecuteSqlInterpolatedAsync($@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
IF @result < 0 THROW 51000, 'Could not acquire the bank submission lock.', 1;");
    }

    private static AppException BankSubmissionLimitReached(int limit, int used) => new(
        "BANK_SUBMISSION_LIMIT_REACHED",
        $"You have reached the limit of {limit} submissions for this problem. Delete one of your submissions to submit again.",
        StatusCodes.Status409Conflict)
    {
        Details = new Dictionary<string, object?> { ["limit"] = limit, ["used"] = used }
    };

    public async Task SetBankSubmissionVisibility(int submissionId, bool isPublished)
    {
        var myStudentId = await CurrentStudentIdOrThrowAsync();
        var submission = await _context.ProblemBankSubmissions
            .FirstOrDefaultAsync(s => s.Id == submissionId);
        if (submission == null)
            throw new AppException($"Submission {submissionId} not found", StatusCodes.Status404NotFound);
        if (submission.StudentId != myStudentId)
            throw new AppException("You can only change your own submissions", StatusCodes.Status403Forbidden);
        await _access.EnsureBankNotRestrictedAsync(submission.ProblemId);

        await using var transaction = await _context.Database.BeginTransactionAsync();
        await LockBankSubmissionsAsync(submission.StudentId, submission.ProblemId);
        await _stats.LockAsync([submission.StudentId], [submission.ProblemId]);
        await _context.Entry(submission).ReloadAsync();
        if (_context.Entry(submission).State == EntityState.Detached)
            throw new AppException($"Submission {submissionId} not found", StatusCodes.Status404NotFound);

        if (submission.IsPublished == isPublished)
            return;

        submission.IsPublished = isPublished;
        await _context.SaveChangesAsync();
        await _stats.RecomputeAsync([submission.StudentId], [submission.ProblemId]);
        await transaction.CommitAsync();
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

        EnsureNotGraded(submission);

        await using var transaction = await _context.Database.BeginTransactionAsync();
        await _contests.AcquireParticipationLockAsync(myStudentId, exclusive: false);
        await _stats.LockContestAsync(submission.ContestId, exclusive: false);
        await _stats.LockAsync([submission.StudentId], [submission.ProblemId]);
        await _context.Entry(submission).ReloadAsync();
        if (_context.Entry(submission).State == EntityState.Detached)
            throw new AppException($"Submission {submissionId} not found", StatusCodes.Status404NotFound);
        EnsureNotGraded(submission);

        await EnsureCanSubmitToContestAsync(submission.ContestId, submission.ProblemId, myStudentId);

        _context.ProblemStudents.Remove(submission);
        await _context.SaveChangesAsync();
        await _stats.RecomputeAsync([submission.StudentId], [submission.ProblemId]);
        await transaction.CommitAsync();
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

        if (!await _contests.IsEligibleAsync(submission.ContestId, myStudentId))
            throw new AppException(
                "NOT_CONTEST_PARTICIPANT",
                "You are not a participant in this contest.",
                StatusCodes.Status403Forbidden);

        submission.IsPublished = isPublished;
        await _context.SaveChangesAsync();
    }
}