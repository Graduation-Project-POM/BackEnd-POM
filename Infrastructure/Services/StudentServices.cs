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
using MIO2.Core.DTOs.StudentDtos;
using MIO2.Infrastructure.Events;
using MIO2.Core.Events.Students;

namespace MIO.Infrastructure.Services
{
    public class StudentServices : IStudentService
    {
        private readonly AppDbContext _dbContext;
        private readonly ICurrentUserService _currentUser;
        private readonly IUserService _userService;
      
        
        private readonly StudentAcceptedEmailHandler _acceptedEmail;
        private readonly ILogger<StudentServices> _logger;

        public StudentServices(AppDbContext dbContext, ICurrentUserService currentUser, IUserService userService,
                               StudentAcceptedEmailHandler acceptedEmail, ILogger<StudentServices> logger)
        {
            _logger = logger;
            _dbContext = dbContext;
            _currentUser= currentUser;
            _userService = userService;
            _acceptedEmail = acceptedEmail;
        }

        public async Task<Student?> CreateStudent(CreateStudentDTO studentDTO)
        {
            var user=await _dbContext.Users.FirstOrDefaultAsync(u=>u.Id==studentDTO.UserId);
            
            if (!await _dbContext.Users.AnyAsync(u => u.Id == studentDTO.UserId))
            {
                throw new AppException(
                    "There is no user with the ID you've entered, please create a new user or use another user ID",
                    StatusCodes.Status404NotFound);
            }

           
            if (await _dbContext.Students.AnyAsync(s => s.UserId == studentDTO.UserId))
            {
                throw new AppException(
                    "This user is already a student, choose another user ID",
                    StatusCodes.Status409Conflict);
            }

            if (user.RoleID != Role.Student)
            {
                throw new AppException("this user is not a student!"
                    ,StatusCodes.Status409Conflict);
            }
           

            var student = new Student
            {
                GradeLevel = studentDTO.GradeLevel,
                City = studentDTO.City,
                SchoolName = studentDTO.SchoolName,
                NationalId = studentDTO.NationalId, 
                UserId = studentDTO.UserId
            };

            _dbContext.Students.Add(student);
            await _dbContext.SaveChangesAsync();
            return student;
        }

        // OD-12: a trainer receives a student's name, school data, account status and
        // results, never the national id, e-mail address or phone number — on every
        // endpoint of this service, lists included.
        private bool HiddenFromCaller => _currentUser.Role == "Trainer";

        // OD-44: a trainer gets the directory record (name, username, grade level, school,
        // governorate, account status) of every accepted student, and the detailed part
        // (results, rank, join year) only for students of the groups they lead.
        // Null means "no restriction" (admins and students are handled by their own rules).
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
            dto.ProblemSolved = null;
            dto.Score = null;
            dto.TotalPoints = null;
            dto.Rank = null;
            dto.JoinYear = null;
            return dto;
        }

        // Lists of students contain profiles of accounts that are students now (a profile
        // left from an earlier role is kept in the database but is not a student).
        // For trainers the directory is further limited to accepted students.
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

            // For a trainer a student who is not in the directory (not accepted, or no
            // longer a student account) does not exist.
            if (student == null ||
                (_currentUser.Role == "Trainer" && (!student.IsAccepted || student.User.RoleID != Role.Student)))
                throw new AppException(
                    $"Student with ID {studentId} not found",
                    StatusCodes.Status404NotFound);

            var withDetail = await StudentsWithDetailForCallerAsync();

            // National id, phone and email are personal data: returned to the student
            // themself and to an admin. Trainers and other students never receive them.
            var seesPersonalData = student.UserId == _currentUser.UserId ||
                                   _currentUser.Role == "Admin";

            return Scoped(withDetail, new StudentResponseDTO
            {
                Id = student.Id,
                GradeLevel = student.GradeLevel,
                City = student.City,
                SchoolName = student.SchoolName,
                NationalId = seesPersonalData ? student.NationalId : null,
                ProblemSolved = student.ProblemSolved,
                Score = student.Score,
                TotalPoints = student.TotalPoints,                  
                Rank = await ComputeRankAsync(student.TotalPoints), 
                JoinYear = student.JoinYear,
                IsAccepted = student.IsAccepted,
                BasicUser = new BasicUserDTO
                {
                    Id = student.UserId,
                    FirstName = student.User.FirstName,
                    LastName = student.User.LastName,
                    Email = seesPersonalData ? student.User.Email : null,
                    UserName = student.User.UserName,
                    PhoneNumber = seesPersonalData ? student.User.PhoneNumber : null
                }
            });
        }

        // Req 7: 1-based rank by TotalPoints (ties share the next-lower rank's
        // neighbours; standard "1 + number of students strictly ahead"). Computed
        // on read so it is always current without a maintenance job.
        private async Task<int> ComputeRankAsync(int totalPoints)
            => await _dbContext.Students.CountAsync(s => s.User.RoleID == Role.Student && s.TotalPoints > totalPoints) + 1;

        public async Task<IEnumerable<StudentResponseDTO>> GetStudentsService()
        {
            var records = await DirectoryFor(_dbContext.Students)
                .Include(s => s.User)
                .ToListAsync();

            
            return records.Select(student => new StudentResponseDTO
            {   
                Id = student.Id,
                GradeLevel = student.GradeLevel,
                City = student.City,
                SchoolName = student.SchoolName,
                NationalId = HiddenFromCaller ? null : student.NationalId,
                ProblemSolved = student.ProblemSolved,
                Score = student.Score,
                JoinYear = student.JoinYear,
                IsAccepted = student.IsAccepted,
                BasicUser = new BasicUserDTO
                {
                    Id = student.UserId,
                    FirstName = student.User.FirstName,
                    LastName = student.User.LastName,
                    Email = HiddenFromCaller ? null : student.User.Email,
                    UserName = student.User.UserName,
                    PhoneNumber = HiddenFromCaller ? null : student.User.PhoneNumber
                }
            });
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
                Students = students.Select(student => Scoped(withDetail, new StudentResponseDTO
                {
                    Id = student.Id,
                    GradeLevel = student.GradeLevel,
                    City = student.City,
                    SchoolName = student.SchoolName,
                    NationalId = HiddenFromCaller ? null : student.NationalId,
                    ProblemSolved = student.ProblemSolved,
                    Score = student.Score,
                    JoinYear = student.JoinYear,
                    IsAccepted = student.IsAccepted,
                    BasicUser = new BasicUserDTO
                    {
                        Id = student.UserId,
                        FirstName = student.User.FirstName,
                        LastName = student.User.LastName,
                        Email = HiddenFromCaller ? null : student.User.Email,
                        UserName = student.User.UserName,
                        PhoneNumber = HiddenFromCaller ? null : student.User.PhoneNumber
                    }
                })).ToList(),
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

                // Incomplete account: no accepted profile is created on the fly.
                throw AccountAccess.IncompleteAccount();
            }

            return student;
        }

        private static StudentResponseDTO MapToResponse(Student student) => new StudentResponseDTO
        {
            Id = student.Id,
            GradeLevel = student.GradeLevel,
            City = student.City,
            SchoolName = student.SchoolName,
            NationalId = student.NationalId,
            ProblemSolved = student.ProblemSolved,
            Score = student.Score,
            TotalPoints = student.TotalPoints,   // Req 6 (Rank set by the caller)
            JoinYear = student.JoinYear,
            IsAccepted = student.IsAccepted,
            BasicUser = student.User == null ? null! : new BasicUserDTO
            {
                Id = student.UserId,
                FirstName = student.User.FirstName,
                LastName = student.User.LastName,
                Email = student.User.Email,
                UserName = student.User.UserName,
                PhoneNumber = student.User.PhoneNumber
            }
        };

        public async Task<StudentResponseDTO?> GetMyStudentService()
        {
            var student = await GetOrCreateCurrentStudent();
            var dto = MapToResponse(student);
            dto.Rank = await ComputeRankAsync(student.TotalPoints);  // Req 7
            return dto;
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

            // Delete the whole account, not just the profile: a profile-less
            // student user could still log in (e.g. a rejected applicant), and
            // the account's other rows block a bare profile delete.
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

            return records.Select(student => Scoped(withDetail, new StudentResponseDTO
            {
                Id = student.Id,
                GradeLevel = student.GradeLevel,
                City = student.City,
                SchoolName = student.SchoolName,
                NationalId = HiddenFromCaller ? null : student.NationalId,
                ProblemSolved = student.ProblemSolved,
                Score = student.Score,
                JoinYear = student.JoinYear,
                IsAccepted = student.IsAccepted,
                BasicUser = new BasicUserDTO
                {
                    Id = student.UserId,
                    FirstName = student.User.FirstName,
                    LastName = student.User.LastName,
                    Email = HiddenFromCaller ? null : student.User.Email,
                    UserName = student.User.UserName,
                    PhoneNumber = HiddenFromCaller ? null : student.User.PhoneNumber
                }
            })).ToList();

        }

        public async Task<IEnumerable<StudentResponseDTO>> GetStudentsByCityService(string city)
        {
           var records= await DirectoryFor(_dbContext.Students)
                .Where(s => s.City == city)
                .Include(s => s.User)
                .ToListAsync();
           var withDetail = await StudentsWithDetailForCallerAsync();


            return records.Select(student => Scoped(withDetail, new StudentResponseDTO
            {
                Id = student.Id,
                GradeLevel = student.GradeLevel,
                City = student.City,
                SchoolName = student.SchoolName,
                NationalId = HiddenFromCaller ? null : student.NationalId,
                ProblemSolved = student.ProblemSolved,
                Score = student.Score,
                JoinYear = student.JoinYear,
                IsAccepted = student.IsAccepted,
                BasicUser = new BasicUserDTO
                {
                    Id = student.UserId,
                    FirstName = student.User.FirstName,
                    LastName = student.User.LastName,
                    Email = HiddenFromCaller ? null : student.User.Email,
                    UserName = student.User.UserName,
                    PhoneNumber = HiddenFromCaller ? null : student.User.PhoneNumber
                }
            })).ToList();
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

            // A registration can be approved only after its owner has confirmed the e-mail
            // address (accounts from before verification existed are exempt).
            if (!student.IsAccepted && student.User.EmailVerifiedAt == null && !student.User.EmailVerificationExempt)
                throw new AppException(
                    "EMAIL_NOT_VERIFIED",
                    "This student has not confirmed their e-mail address yet, so the registration cannot be approved.",
                    StatusCodes.Status409Conflict);

            // The change from "pending" to "accepted" happens in one conditional statement,
            // so of several simultaneous or repeated requests exactly one performs it, and
            // only that one produces the e-mail. Accepting an accepted student changes nothing.
            var becameAccepted = await _dbContext.Students
                .Where(s => s.Id == studentId && !s.IsAccepted)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsAccepted, true)) == 1;
            student.IsAccepted = true;
            _dbContext.Entry(student).Property(s => s.IsAccepted).IsModified = false;

            if (becameAccepted)
            {
                // The acceptance is already saved. A mail problem must not undo it or turn
                // the request into an error; it is logged (without the address).
                try
                {
                    await _acceptedEmail.Handle(new StudentAcceptedEvent(student.Id, student.User.Email, student.User.FirstName));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The acceptance e-mail for student {StudentId} could not be sent.", student.Id);
                }
            }


            return  new StudentResponseDTO
            {
                Id = student.Id,
                GradeLevel = student.GradeLevel,
                City = student.City,
                SchoolName = student.SchoolName,
                NationalId = HiddenFromCaller ? null : student.NationalId,
                ProblemSolved = student.ProblemSolved,
                Score = student.Score,
                JoinYear = student.JoinYear,
                IsAccepted = student.IsAccepted,
                BasicUser = new BasicUserDTO
                {
                    Id = student.UserId,
                    FirstName = student.User.FirstName,
                    LastName = student.User.LastName,
                    Email = HiddenFromCaller ? null : student.User.Email,
                    UserName = student.User.UserName,
                    PhoneNumber = HiddenFromCaller ? null : student.User.PhoneNumber
                }
            };
        }
    }
}