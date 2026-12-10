using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Settings;
using MIO.Core.DTOs.StudentDTO;
using MIO.Core.DTOs.StudentDtos;
using MIO.Core.DTOs.UserDtos;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO.Infrastructure.Events;
using MIO.Core.Events.Students;

namespace MIO.Infrastructure.Services
{
    public class StudentServices : IStudentService
    {
        private readonly AppDbContext _dbContext;
        private readonly ICurrentUserService _currentUser;
        private readonly IUserService _userService;
      
        
        private readonly StudentAcceptedEmailHandler _acceptedEmail;
        private readonly ILogger<StudentServices> _logger;
        private readonly StudentStatistics _stats;

        public StudentServices(AppDbContext dbContext, ICurrentUserService currentUser, IUserService userService,
                               StudentAcceptedEmailHandler acceptedEmail, ILogger<StudentServices> logger,
                               StudentStatistics stats)
        {
            _stats = stats;
            _logger = logger;
            _dbContext = dbContext;
            _currentUser= currentUser;
            _userService = userService;
            _acceptedEmail = acceptedEmail;
        }

        private bool HiddenFromCaller => _currentUser.Role == "Trainer";

        private async Task<HashSet<int>?> StudentsWithDetailForCallerAsync()
        {
            if (_currentUser.Role != "Trainer") return null;
            var ids = await _dbContext.GroupStudents
                .Where(gs => gs.Group.Trainer != null && gs.Group.Trainer.UserId == _currentUser.UserId)
                .Select(gs => gs.StudentId)
                .Distinct()
                .ToListAsync();
            return ids.ToHashSet();
        }

        private static StudentResponseDTO Scoped(HashSet<int>? withDetail, StudentResponseDTO dto)
        {
            if (withDetail == null || withDetail.Contains(dto.Id)) return dto;
            dto.BankSolved = null;
            dto.ContestSolved = null;
            dto.TotalSolved = null;
            dto.ProblemSolved = null;
            dto.Score = null;
            dto.TotalPoints = null;
            dto.Rank = null;
            dto.GradedCount = null;
            dto.GradedPoints = null;
            dto.GradedMaxPoints = null;
            dto.AverageGradePercent = null;
            dto.JoinYear = null;
            return dto;
        }

        private async Task<List<StudentResponseDTO>> WithStatisticsAsync(
            IReadOnlyList<(Student Student, StudentResponseDTO Dto)> rows, HashSet<int>? withDetail)
        {
            var visibleIds = rows.Select(r => r.Student.Id)
                .Where(id => withDetail == null || withDetail.Contains(id))
                .ToList();
            var breakdown = await _stats.BreakdownAsync(visibleIds);
            var ranks = await _stats.RanksAsync(visibleIds);
            var grades = await _stats.GradesAsync(visibleIds);

            foreach (var (student, dto) in rows)
            {
                if (!breakdown.TryGetValue(student.Id, out var b)) continue;
                if (grades.TryGetValue(student.Id, out var g))
                {
                    dto.GradedCount = g.GradedCount;
                    dto.GradedPoints = g.EarnedPoints;
                    dto.GradedMaxPoints = g.MaxPoints;
                    dto.AverageGradePercent = g.AveragePercent;
                }
                dto.BankSolved = b.BankSolved;
                dto.ContestSolved = b.ContestSolved;
                dto.TotalSolved = student.ProblemSolved;
                dto.ProblemSolved = student.ProblemSolved;
                dto.TotalPoints = student.TotalPoints;
                dto.Score = student.TotalPoints;
                dto.Rank = ranks.GetValueOrDefault(student.Id);
            }

            return rows.Select(r => Scoped(withDetail, r.Dto)).ToList();
        }

        private static StudentResponseDTO Describe(Student student, bool seesPersonalData) => new()
        {
            Id = student.Id,
            GradeLevel = student.GradeLevel,
            City = student.City,
            SchoolName = student.SchoolName,
            NationalId = seesPersonalData ? student.NationalId : null,
            JoinYear = student.JoinYear,
            IsAccepted = student.IsAccepted,
            BasicUser = student.User == null ? null! : new BasicUserDTO
            {
                Id = student.UserId,
                FirstName = student.User.FirstName,
                LastName = student.User.LastName,
                Email = seesPersonalData ? student.User.Email : null,
                UserName = student.User.UserName,
                PhoneNumber = seesPersonalData ? student.User.PhoneNumber : null
            }
        };

        private Task<List<StudentResponseDTO>> DescribeAllAsync(IEnumerable<Student> students, bool seesPersonalData, HashSet<int>? withDetail) =>
            WithStatisticsAsync(students.Select(s => (s, Describe(s, seesPersonalData))).ToList(), withDetail);

        private IQueryable<Student> DirectoryFor(IQueryable<Student> students)
        {
            var current = students.Where(s => s.User.RoleID == Role.Student);
            return _currentUser.Role == "Trainer" ? current.Where(s => s.IsAccepted) : current;
        }

        public async Task<StudentResponseDTO?> GetStudentByIDService(int studentId)
        {
            var student = await _dbContext.Students
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.Id == studentId);

            if (student == null ||
                (_currentUser.Role == "Trainer" && (!student.IsAccepted || student.User.RoleID != Role.Student)))
                throw new AppException(
                    $"Student with ID {studentId} not found",
                    StatusCodes.Status404NotFound);

            var withDetail = await StudentsWithDetailForCallerAsync();

            var seesPersonalData = student.UserId == _currentUser.UserId ||
                                   _currentUser.Role == "Admin";

            return (await DescribeAllAsync([student], seesPersonalData, withDetail))[0];
        }

        public async Task<IEnumerable<StudentResponseDTO>> GetStudentsService()
        {
            var records = await DirectoryFor(_dbContext.Students)
                .Include(s => s.User)
                .ToListAsync();

            return await DescribeAllAsync(records, !HiddenFromCaller, await StudentsWithDetailForCallerAsync());
        }

        public async Task<MultipleStudentsResponseDTO> GetMultipleStudentsService(IEnumerable<int> ids)
        {
            var idList = ids.ToList();

            var students = await DirectoryFor(_dbContext.Students)
                .Where(s => idList.Contains(s.Id))
                .Include(s => s.User)
                .ToListAsync();
            var withDetail = await StudentsWithDetailForCallerAsync();

            var foundIds = students.Select(s => s.Id).ToList();
            var missingIds = idList.Except(foundIds).ToList();

            return new MultipleStudentsResponseDTO
            {
                Students = await DescribeAllAsync(students, !HiddenFromCaller, withDetail),
                MissingIds = missingIds
            };
        }
        
        public async Task<Student?> UpdateStudentService(int id, UpdateStudentDTO studentDTO)
        {
            var existingStudent = await _dbContext.Students
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.Id == id);

            if (existingStudent == null)
            {
                throw new AppException(
                    $"Student with ID {id} not found",
                    StatusCodes.Status404NotFound);
            }

            existingStudent.GradeLevel = studentDTO.GradeLevel;
            existingStudent.City = studentDTO.City;
            existingStudent.SchoolName = studentDTO.SchoolName;
            existingStudent.NationalId = studentDTO.NationalId;
           

            _dbContext.Students.Update(existingStudent);
            await _dbContext.SaveChangesAsync();

            return existingStudent;
        }

        private async Task<Student> GetOrCreateCurrentStudent()
        {
            var userId = _currentUser.UserId;
            var student = await _dbContext.Students
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.UserId == userId);

            if (student == null)
            {
                var user = await _dbContext.Users.FindAsync(userId);
                if (user == null || user.RoleID != Role.Student)
                    throw new AppException("Only students have a student profile", StatusCodes.Status403Forbidden);

                throw AccountAccess.IncompleteAccount();
            }

            return student;
        }

        public async Task<StudentResponseDTO?> GetMyStudentService()
        {
            var student = await GetOrCreateCurrentStudent();
            return (await DescribeAllAsync([student], seesPersonalData: true, withDetail: null))[0];
        }

        public async Task<Student?> UpdateMyStudentService(UpdateStudentDTO studentDTO)
        {
            var student = await GetOrCreateCurrentStudent();

            student.GradeLevel = studentDTO.GradeLevel;
            student.City = studentDTO.City;
            student.SchoolName = studentDTO.SchoolName;
            student.NationalId = studentDTO.NationalId;

            await _dbContext.SaveChangesAsync();
            return student;
        }

        public async Task<Student?> DeleteStudentService(int id)
        {
            var existingStudent = await _dbContext.Students.FindAsync(id);

            if (existingStudent == null)
                throw new AppException(
                    $"Student with ID {id} not found",
                    StatusCodes.Status404NotFound);

            await _userService.DeleteUserService(existingStudent.UserId);

            return existingStudent;
        }

        
        public async Task<IEnumerable<StudentResponseDTO>> GetAcceptedStudentsService()
        {
            var records= await DirectoryFor(_dbContext.Students)
                .Where(s => s.IsAccepted)
                .Include(s => s.User)
                .ToListAsync();
            var withDetail = await StudentsWithDetailForCallerAsync();

            return await DescribeAllAsync(records, !HiddenFromCaller, withDetail);
        }

        public async Task<IEnumerable<StudentResponseDTO>> GetStudentsByCityService(string city)
        {
           var records= await DirectoryFor(_dbContext.Students)
                .Where(s => s.City == city)
                .Include(s => s.User)
                .ToListAsync();
           var withDetail = await StudentsWithDetailForCallerAsync();

            return await DescribeAllAsync(records, !HiddenFromCaller, withDetail);
        }

        public async Task<StudentResponseDTO?> AcceptStudentService(int studentId)
        {
            var student = await _dbContext.Students
                              .Include(s => s.User)  
                              .FirstOrDefaultAsync(s => s.Id == studentId);

            if (student == null)
                throw new AppException(
                    $"Student with ID {studentId} not found",
                    StatusCodes.Status404NotFound);

            if (!student.IsAccepted && student.User.EmailVerifiedAt == null && !student.User.EmailVerificationExempt)
                throw new AppException(
                    "EMAIL_NOT_VERIFIED",
                    "This student has not confirmed their e-mail address yet, so the registration cannot be approved.",
                    StatusCodes.Status409Conflict);

            bool becameAccepted;
            await using (var transaction = await _dbContext.Database.BeginTransactionAsync())
            {
                becameAccepted = await _dbContext.Students
                    .Where(s => s.Id == studentId && !s.IsAccepted)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsAccepted, true)) == 1;
                student.IsAccepted = true;
                _dbContext.Entry(student).Property(s => s.IsAccepted).IsModified = false;

                if (becameAccepted)
                    await _acceptedEmail.Handle(new StudentAcceptedEvent(student.Id, student.User.Email, student.User.FirstName), student.UserId);

                await transaction.CommitAsync();
            }
            if (becameAccepted) _acceptedEmail.Committed();


            return (await DescribeAllAsync([student], !HiddenFromCaller, await StudentsWithDetailForCallerAsync()))[0];
        }
    }
}