using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MIO.Core.DTOs;
using MIO.Core.Settings;
using MIO.Core.DTOs.StudentDtos;
using MIO.Core.DTOs.TrainerDtos;
using MIO.Core.DTOs.UserDtos;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Interfaces;

namespace MIO.Infrastructure.Services
{
    public class UserServices : IUserService
    {
        private readonly AppDbContext _dbContext;
        private readonly ICurrentUserService _currentUser;

        private readonly TimeProvider _time;

        private readonly AccountLinkService _links;
        private readonly ILogger<UserServices> _logger;

        public const string SignInFailedMessage =
            "Unable to sign in. Please check your credentials and ensure that your account activation is complete.";

        private readonly MIO.Infrastructure.Media.MediaService _media;
        private readonly StudentStatistics _stats;

        public UserServices(AppDbContext dbContext, ICurrentUserService currentUser, TimeProvider timeProvider,
                            AccountLinkService links, ILogger<UserServices> logger,
                            MIO.Infrastructure.Media.MediaService media, StudentStatistics stats)
        {
            _media = media;
            _stats = stats;
            _logger = logger;
            _links = links;
            _dbContext = dbContext;
            _currentUser = currentUser;
            _time = timeProvider;
        }

        public async Task<CreatedUserResult> CreateUser(CreateUserDTO userDTO)
        {
            EnsureSupportedRole(userDTO.RoleID);
            var profileImage = NoProfileImageForSomeoneElse(userDTO.ProfileImageUrl);
            userDTO.Email = userDTO.Email?.Trim() ?? string.Empty;

            var userName = await ResolveUserName(userDTO);
            var phoneNumber = await ResolvePhoneNumber(userDTO.PhoneNumber);

            var passwordSupplied = !string.IsNullOrEmpty(userDTO.Password);
            var password = passwordSupplied ? userDTO.Password! : Security.GenerateRandomPassword() + Guid.NewGuid().ToString("N");

            var (passwordHash, passwordSalt) = await PasswordHashGate.RunAsync(() =>
            {
                Security.CreatePasswordHash(password, out byte[] h, out byte[] s);
                return (h, s);
            });

            var userNameGenerated = string.IsNullOrWhiteSpace(userDTO.UserName);
            User user;
            for (var attempt = 1; ; attempt++)
            {
                user = new User
                {
                    FirstName = userDTO.FirstName,
                    MiddleName = userDTO.MiddleName,
                    LastName = userDTO.LastName,
                    Email = userDTO.Email,
                    UserName = userName,
                    PasswordHash = passwordHash,
                    PasswordSalt = passwordSalt,
                    PhoneNumber = phoneNumber,
                    Gender = userDTO.Gender,
                    ProfileImageUrl = profileImage,
                    IsActive = userDTO.IsActive ?? true,
                    CreatedAt = _time.GetUtcNow().UtcDateTime,
                    LastUpdatedAt = _time.GetUtcNow().UtcDateTime,
                    RoleID = userDTO.RoleID,
                    EmailVerifiedAt = null,
                    EmailVerificationExempt = false,
                    MustChangePassword = passwordSupplied
                };

                await using var transaction = await _dbContext.Database.BeginTransactionAsync();
                try
                {
                    _dbContext.Users.Add(user);
                    await _dbContext.SaveChangesAsync();
                    await EnsureRoleProfile(user);
                    await transaction.CommitAsync();
                    break;
                }
                catch (DbUpdateException ex) when (UniqueViolations.Any(ex))
                {
                    await transaction.RollbackAsync();
                    _dbContext.ChangeTracker.Clear();
                    if (PhoneNumbers.IsDuplicatePhone(ex))
                        throw PhoneNumberInUse();
                    if (UniqueViolations.Is(ex, UniqueViolations.UserEmail))
                        throw EmailInUse();
                    if (UniqueViolations.Is(ex, UniqueViolations.UserName) && userNameGenerated && attempt < MaxGeneratedUserNameAttempts)
                    {
                        userName = await ResolveUserName(userDTO);
                        continue;
                    }
                    if (UniqueViolations.Is(ex, UniqueViolations.UserName))
                        throw UserNameInUse();
                    throw;
                }
            }

            if (passwordSupplied)
                await _links.SendVerificationAsync(user);
            else
                await _links.SendActivationAsync(user);

            return new CreatedUserResult { User = user, ActivationLinkSent = !passwordSupplied };
        }

        private async Task<string?> ResolvePhoneNumber(string? phoneNumber, int? exceptUserId = null)
        {
            var normalized = PhoneNumbers.Normalize(phoneNumber);
            if (normalized != null &&
                await _dbContext.Users.AnyAsync(u => u.PhoneNumber == normalized && u.Id != exceptUserId))
                throw PhoneNumberInUse();
            return normalized;
        }

        private static AppException PhoneNumberInUse() =>
            new("PHONE_EXISTS", "This phone number is already registered to another account", StatusCodes.Status409Conflict);

        private static AppException EmailInUse() =>
            new("EMAIL_EXISTS", "Email is already in use", StatusCodes.Status409Conflict);

        private static AppException UserNameInUse() =>
            new("USERNAME_EXISTS", "Username already exists", StatusCodes.Status409Conflict);

        private const int MaxGeneratedUserNameAttempts = 5;

        private async Task SaveUserChangesAsync()
        {
            try
            {
                await _dbContext.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (PhoneNumbers.IsDuplicatePhone(ex))
            {
                throw PhoneNumberInUse();
            }
        }

        private async Task<string> ResolveUserName(CreateUserDTO userDTO)
        {
            if (await _dbContext.Users.AnyAsync(u => u.Email == userDTO.Email))
                throw EmailInUse();

            if (!string.IsNullOrWhiteSpace(userDTO.UserName))
            {
                var requested = userDTO.UserName.Trim();
                if (await _dbContext.Users.AnyAsync(u => u.UserName == requested))
                    throw UserNameInUse();
                return requested;
            }

            static string Clean(string? s) =>
                new string((s ?? "").Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

            var first = Clean(userDTO.FirstName);
            var last = Clean(userDTO.LastName);
            var baseName = string.Join(".", new[] { first, last }.Where(p => p.Length > 0));
            if (baseName.Length < 4)
                baseName = Clean(userDTO.Email?.Split('@')[0]);
            if (baseName.Length < 4)
                baseName = "user" + baseName;
            if (baseName.Length > 56)
                baseName = baseName[..56];

            var taken = await _dbContext.Users
                .Where(u => u.UserName.StartsWith(baseName))
                .Select(u => u.UserName)
                .ToListAsync();
            var takenSet = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);

            var candidate = baseName;
            for (var i = 2; takenSet.Contains(candidate); i++)
                candidate = baseName + i;
            return candidate;
        }

        private async Task EnsureRoleProfile(User user, bool accepted = true, bool acceptExisting = false)
        {
            if (accepted && acceptExisting)
            {
                if (user.RoleID == Role.Student)
                    await _dbContext.Students.Where(s => s.UserId == user.Id && !s.IsAccepted)
                        .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsAccepted, true));
                else if (user.RoleID == Role.Trainer)
                    await _dbContext.Trainers.Where(t => t.UserId == user.Id && !t.IsAccepted)
                        .ExecuteUpdateAsync(u => u.SetProperty(t => t.IsAccepted, true));
            }

            if (user.RoleID == Role.Student &&
                !await _dbContext.Students.AnyAsync(s => s.UserId == user.Id))
            {
                _dbContext.Students.Add(new Student
                {
                    UserId = user.Id,
                    GradeLevel = "",
                    City = "",
                    SchoolName = "",
                    NationalId = "",
                    IsAccepted = accepted,
                    JoinYear = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime)
                });
                await _dbContext.SaveChangesAsync();
            }
            else if (user.RoleID == Role.Trainer &&
                !await _dbContext.Trainers.AnyAsync(t => t.UserId == user.Id))
            {
                _dbContext.Trainers.Add(new Trainer
                {
                    UserId = user.Id,
                    Specialization = "",
                    IsAccepted = accepted
                });
                await _dbContext.SaveChangesAsync();
            }
        }

        public async Task<CreatedUserResult> RegisterUser(CreateUserDTO userDTO)
        {
            if (userDTO.RoleID != Role.Student)
                throw new AppException("INVALID_ROLE", "Only students can sign up", StatusCodes.Status400BadRequest);

            if (!string.IsNullOrWhiteSpace(userDTO.ProfileImageUrl))
                throw MIO.Infrastructure.Media.MediaService.InvalidReference();

            if (string.IsNullOrWhiteSpace(userDTO.Password))
                throw new AppException("PASSWORD_REQUIRED", "A password is required to sign up", StatusCodes.Status400BadRequest);

            userDTO.Email = userDTO.Email?.Trim() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(userDTO.UserName) &&
                await _dbContext.Users.AnyAsync(u => u.UserName == userDTO.UserName.Trim()))
                throw new AppException("USERNAME_EXISTS", "Username already exists", StatusCodes.Status409Conflict);

            var password = userDTO.Password;
            var (passwordHash, passwordSalt) = await PasswordHashGate.RunAsync(() =>
            {
                Security.CreatePasswordHash(password, out byte[] h, out byte[] s);
                return (h, s);
            });

            var normalizedPhone = PhoneNumbers.Normalize(userDTO.PhoneNumber);
            var existingOwnerIds = await _dbContext.Users
                .Where(u => u.Email == userDTO.Email || (normalizedPhone != null && u.PhoneNumber == normalizedPhone))
                .Select(u => u.Id)
                .ToListAsync();
            if (existingOwnerIds.Count > 0)
            {
                foreach (var ownerId in existingOwnerIds)
                    await _links.NotifyOwnerOfRegistrationAttemptAsync(ownerId);
                return new CreatedUserResult { User = null, ActivationLinkSent = false };
            }

            string userName;
            try
            {
                userName = await ResolveUserName(userDTO);
            }
            catch (AppException ex) when (ex.ErrorCode == "EMAIL_EXISTS")
            {
                return new CreatedUserResult { User = null, ActivationLinkSent = false };
            }
            var phoneNumber = normalizedPhone;
            var userNameGenerated = string.IsNullOrWhiteSpace(userDTO.UserName);

            User user;
            for (var attempt = 1; ; attempt++)
            {
                user = new User
                {
                    FirstName = userDTO.FirstName,
                    MiddleName = userDTO.MiddleName,
                    LastName = userDTO.LastName,
                    Email = userDTO.Email,
                    UserName = userName,
                    PasswordHash = passwordHash,
                    PasswordSalt = passwordSalt,
                    PhoneNumber = phoneNumber,
                    Gender = userDTO.Gender,
                    ProfileImageUrl = string.Empty,
                    IsActive = true,
                    CreatedAt = _time.GetUtcNow().UtcDateTime,
                    LastUpdatedAt = _time.GetUtcNow().UtcDateTime,
                    RoleID = userDTO.RoleID
                };

                await using var transaction = await _dbContext.Database.BeginTransactionAsync();
                try
                {
                    _dbContext.Users.Add(user);
                    await _dbContext.SaveChangesAsync();
                    await EnsureRoleProfile(user, accepted: false);
                    await transaction.CommitAsync();
                    break;
                }
                catch (DbUpdateException ex) when (UniqueViolations.Any(ex))
                {
                    await transaction.RollbackAsync();
                    _dbContext.ChangeTracker.Clear();
                    if (UniqueViolations.Is(ex, UniqueViolations.UserName) && userNameGenerated && attempt < MaxGeneratedUserNameAttempts)
                    {
                        try
                        {
                            userName = await ResolveUserName(userDTO);
                        }
                        catch (AppException again) when (again.ErrorCode == "EMAIL_EXISTS")
                        {
                            return new CreatedUserResult { User = null, ActivationLinkSent = false };
                        }
                        continue;
                    }
                    return new CreatedUserResult { User = null, ActivationLinkSent = false };
                }
            }
            await _links.SendVerificationAsync(user);
            return new CreatedUserResult { User = user, ActivationLinkSent = false };
        }

        public async Task<User?> GetUserService(AuthenticationRequest request)
        {
            var userName = (request.UserName ?? string.Empty).Trim();
            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.UserName == userName);

            var (hash, salt) = user != null ? (user.PasswordHash, user.PasswordSalt) : await DecoyPassword.Value;
            var passwordMatches = await PasswordHashGate.RunAsync(() => Security.VerifyPasswordHash(request.Password, hash, salt));

            var neverVerified = user != null && user.EmailVerifiedAt == null && !user.EmailVerificationExempt;
            if (user == null || !passwordMatches || neverVerified)
                throw new AppException("INVALID_CREDENTIALS", SignInFailedMessage, StatusCodes.Status401Unauthorized);

            var denial = await AccountAccess.DenialAsync(_dbContext, user, StatusCodes.Status403Forbidden);
            if (denial != null)
                throw denial;

            return user;
        }

        private static readonly Lazy<Task<(byte[] Hash, byte[] Salt)>> DecoyPassword = new(() =>
            PasswordHashGate.RunAsync(() =>
            {
                Security.CreatePasswordHash(Security.GenerateRandomPassword(), out var hash, out var salt);
                return (hash, salt);
            }));

        public async Task ChangeOwnPasswordAsync(string currentPassword, string newPassword, Guid? keepSessionId)
        {
            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.Id == _currentUser.UserId)
                       ?? throw new AppException("USER_NOT_FOUND", "User not found", StatusCodes.Status404NotFound);

            var matches = await PasswordHashGate.RunAsync(() =>
                Security.VerifyPasswordHash(currentPassword ?? string.Empty, user.PasswordHash, user.PasswordSalt));
            if (!matches)
                throw new AppException("INVALID_CREDENTIALS", "The current password is not correct", StatusCodes.Status400BadRequest);

            if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8)
                throw new AppException("WEAK_PASSWORD", "The new password must be at least 8 characters long", StatusCodes.Status400BadRequest);

            if (newPassword == currentPassword)
                throw new AppException("PASSWORD_UNCHANGED", "The new password must be different from the current one", StatusCodes.Status400BadRequest);

            var (hash, salt) = await PasswordHashGate.RunAsync(() =>
            {
                Security.CreatePasswordHash(newPassword, out var h, out var s);
                return (h, s);
            });

            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            user.PasswordHash = hash;
            user.PasswordSalt = salt;
            user.MustChangePassword = false;
            user.LastUpdatedAt = _time.GetUtcNow().UtcDateTime;
            await _dbContext.SaveChangesAsync();
            await MIO.Infrastructure.Services.SessionRevocation.RevokeAllAsync(
                _dbContext, user.Id, SessionRevocationReason.PasswordChanged, _time.GetUtcNow().UtcDateTime, keepSessionId);
            await transaction.CommitAsync();
        }

        public async Task<UserResponseDTO?> GetUserByIDService(int UserId)
        {
            var user = await _dbContext.Users
                .Include(u => u.Trainer)
                .Include(u => u.Student)
                .FirstOrDefaultAsync(u => u.Id == UserId);

            if (user == null)
                throw new AppException("USER_NOT_FOUND", $"User with ID {UserId} not found", StatusCodes.Status404NotFound);

            var userResponse = new UserResponseDTO
            {
                Id = user.Id,
                FirstName = user.FirstName,
                MiddleName = user.MiddleName,
                LastName = user.LastName,
                Email = user.Email,
                UserName = user.UserName,
                PhoneNumber = user.PhoneNumber,
                Gender = user.Gender,
                ProfileImageUrl = user.ProfileImageUrl,
                Bio = user.Bio,
                IsActive = user.IsActive,
                EmailVerified = user.EmailVerifiedAt != null,
                EmailVerificationExempt = user.EmailVerificationExempt,
                MustChangePassword = user.MustChangePassword,
                CreatedAt = user.CreatedAt,
                LastUpdatedAt = user.LastUpdatedAt,
            };

            if (user.Trainer != null)
                userResponse.BasicTrainer = new BasicTrainerDTO
                {
                    Id = user.Trainer.Id,
                    Specialization = user.Trainer.Specialization
                };

            if (user.Student != null)
            {
                userResponse.BasicStudent = new BasicStudentDTO
                {
                    Id = user.Student.Id,
                    City = user.Student.City,
                    GradeLevel = user.Student.GradeLevel,
                    JoinYear = user.Student.JoinYear,
                    NationalId = user.Student.NationalId,
                    SchoolName = user.Student.SchoolName,
                    TotalSolved = user.Student.ProblemSolved,
                    TotalPoints = user.Student.TotalPoints,
                };
                await FillStudentStatisticsAsync([userResponse.BasicStudent]);
            }

            return userResponse;
        }

        private async Task FillStudentStatisticsAsync(IReadOnlyCollection<BasicStudentDTO> blocks)
        {
            var ids = blocks.Select(b => b.Id).ToList();
            var breakdown = await _stats.BreakdownAsync(ids);
            var ranks = await _stats.RanksAsync(ids);
            foreach (var block in blocks)
            {
                var b = breakdown[block.Id];
                block.BankSolved = b.BankSolved;
                block.ContestSolved = b.ContestSolved;
                block.ProblemSolved = block.TotalSolved;
                block.Score = block.TotalPoints;
                block.Rank = ranks.GetValueOrDefault(block.Id) ?? 0;
            }
        }

        public async Task<IEnumerable<ApprovalResponseDTO>> GetApprovalsService()
        {
            var students = await _dbContext.Students
                .Where(s => s.User.RoleID == Role.Student)
                .Select(s => new ApprovalResponseDTO
                {
                    UserId = s.UserId,
                    ProfileId = s.Id,
                    Role = "Student",
                    FirstName = s.User.FirstName,
                    LastName = s.User.LastName,
                    Email = s.User.Email,
                    PhoneNumber = s.User.PhoneNumber,
                    IsAccepted = s.IsAccepted,
                    EmailVerified = s.User.EmailVerifiedAt != null,
                    CanBeApproved = s.User.EmailVerifiedAt != null || s.User.EmailVerificationExempt,
                    CreatedAt = s.User.CreatedAt,
                    GradeLevel = s.GradeLevel,
                })
                .ToListAsync();

            var trainers = await _dbContext.Trainers
                .Where(t => !t.IsAccepted && t.User.RoleID == Role.Trainer)
                .Select(t => new ApprovalResponseDTO
                {
                    UserId = t.UserId,
                    ProfileId = t.Id,
                    Role = "Trainer",
                    FirstName = t.User.FirstName,
                    LastName = t.User.LastName,
                    Email = t.User.Email,
                    PhoneNumber = t.User.PhoneNumber,
                    IsAccepted = t.IsAccepted,
                    EmailVerified = t.User.EmailVerifiedAt != null,
                    CanBeApproved = t.User.EmailVerifiedAt != null || t.User.EmailVerificationExempt,
                    CreatedAt = t.User.CreatedAt,
                    Specialization = t.Specialization,
                })
                .ToListAsync();

            return students.Concat(trainers)
                .OrderByDescending(a => a.CreatedAt)
                .ThenByDescending(a => a.UserId)
                .ToList();
        }

        public async Task<IEnumerable<UserResponseDTO>> GetUsersService()
        {
            var users = await _dbContext.Users
                .OrderByDescending(user => user.CreatedAt)
                .ThenByDescending(user => user.Id)
                .Select(user => new UserResponseDTO
                {
                    Id = user.Id,
                    FirstName = user.FirstName,
                    MiddleName = user.MiddleName,
                    LastName = user.LastName,
                    Email = user.Email,
                    UserName = user.UserName,
                    PhoneNumber = user.PhoneNumber,
                    Gender = user.Gender,
                    ProfileImageUrl = user.ProfileImageUrl,
                    Bio = user.Bio,
                    IsActive = user.IsActive,
                    EmailVerified = user.EmailVerifiedAt != null,
                    EmailVerificationExempt = user.EmailVerificationExempt,
                    MustChangePassword = user.MustChangePassword,
                    CreatedAt = user.CreatedAt,
                    LastUpdatedAt = user.LastUpdatedAt,
                    BasicTrainer = user.Trainer != null
                        ? new BasicTrainerDTO
                        {
                            Id = user.Trainer.Id,
                            Specialization = user.Trainer.Specialization
                        }
                        : null,
                    BasicStudent = user.Student != null
                        ? new BasicStudentDTO
                        {
                            Id = user.Student.Id,
                            City = user.Student.City,
                            GradeLevel = user.Student.GradeLevel,
                            JoinYear = user.Student.JoinYear,
                            NationalId = user.Student.NationalId,
                            SchoolName = user.Student.SchoolName,
                            TotalSolved = user.Student.ProblemSolved,
                            TotalPoints = user.Student.TotalPoints
                        }
                        : null
                })
                .ToListAsync();

            await FillStudentStatisticsAsync(users.Where(u => u.BasicStudent != null).Select(u => u.BasicStudent!).ToList());
            return users;
        }

        public async Task<User?> UpdateUserService(int id, AdminUpdateUserDTO userDTO)
        {
            if (userDTO.RoleID.HasValue)
                EnsureSupportedRole(userDTO.RoleID.Value);

            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            await AccountTokenService.LockAccountAsync(_dbContext, id);

            var existingUser = await ApplyProfileUpdate(id, userDTO);

            var roleChanged = userDTO.RoleID.HasValue && userDTO.RoleID.Value != existingUser.RoleID;
            var deactivated = userDTO.IsActive == false && existingUser.IsActive;
            if (id == _currentUser.UserId && (roleChanged || deactivated))
                throw new AppException("CANNOT_CHANGE_OWN_ACCESS", "You can't change your own role or deactivate your own account", StatusCodes.Status400BadRequest);

            if (roleChanged)
                await EnsureRoleCanChangeAsync(existingUser);

            if (existingUser.RoleID == Role.Admin && (roleChanged || deactivated))
                await EnsureAnotherEffectiveAdminRemainsAsync(existingUser.Id);

            if (userDTO.RoleID.HasValue)
                existingUser.RoleID = userDTO.RoleID.Value;
            if (userDTO.IsActive.HasValue)
                existingUser.IsActive = userDTO.IsActive.Value;

            var passwordChanged = !string.IsNullOrEmpty(userDTO.NewPassword);
            if (passwordChanged)
            {
                var (passwordHash, passwordSalt) = await PasswordHashGate.RunAsync(() =>
                {
                    Security.CreatePasswordHash(userDTO.NewPassword!, out byte[] h, out byte[] s);
                    return (h, s);
                });
                existingUser.PasswordHash = passwordHash;
                existingUser.PasswordSalt = passwordSalt;
                existingUser.MustChangePassword = true;
            }

            await SaveUserChangesAsync();

            if (passwordChanged || roleChanged || deactivated)
                await MIO.Infrastructure.Services.SessionRevocation.RevokeAllAsync(
                    _dbContext, existingUser.Id,
                    roleChanged ? SessionRevocationReason.RoleChanged
                    : deactivated ? SessionRevocationReason.Deactivated
                    : SessionRevocationReason.PasswordChanged,
                    _time.GetUtcNow().UtcDateTime);


            await EnsureRoleProfile(existingUser, acceptExisting: roleChanged);
            await AfterProfileSavedAsync(existingUser);

            await transaction.CommitAsync();
            return existingUser;
        }

        private async Task EnsureAnotherEffectiveAdminRemainsAsync(int adminBeingRemovedId)
        {
            await _dbContext.Database.ExecuteSqlRawAsync(@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource = 'pmo:administrators', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
IF @result < 0 THROW 51000, 'Could not acquire the administrators lock.', 1;");

            var othersRemain = await _dbContext.Users.AnyAsync(u =>
                u.Id != adminBeingRemovedId &&
                u.RoleID == Role.Admin &&
                u.IsActive &&
                (u.EmailVerifiedAt != null || u.EmailVerificationExempt));

            if (!othersRemain)
                throw new AppException(
                    "LAST_ADMIN",
                    "This is the last administrator who can sign in. Make another account an administrator first.",
                    StatusCodes.Status409Conflict);

            var actorStillAdmin = await _dbContext.Users.AnyAsync(u =>
                u.Id == _currentUser.UserId && u.RoleID == Role.Admin && u.IsActive);
            if (!actorStillAdmin)
                throw new AppException("FORBIDDEN", "You are no longer an administrator.", StatusCodes.Status403Forbidden);
        }

        private static void EnsureSupportedRole(Role role)
        {
            if (!Enum.IsDefined(role))
                throw new AppException("INVALID_ROLE", "The role is not one of the supported roles.", StatusCodes.Status400BadRequest);
        }

        private async Task EnsureRoleCanChangeAsync(User user)
        {
            var blockers = new List<string>();

            if (user.RoleID == Role.Student)
            {
                var studentIds = _dbContext.Students.Where(s => s.UserId == user.Id).Select(s => s.Id);
                if (await _dbContext.ProblemStudents.AnyAsync(x => studentIds.Contains(x.StudentId)))
                    blockers.Add("contest submissions and results");
                if (await _dbContext.ProblemBankSubmissions.AnyAsync(x => studentIds.Contains(x.StudentId)))
                    blockers.Add("problem-bank submissions");
                if (await _dbContext.GroupStudents.AnyAsync(x => studentIds.Contains(x.StudentId)))
                    blockers.Add("group memberships");
                if (await _dbContext.ContestStudents.AnyAsync(x => studentIds.Contains(x.StudentId)))
                    blockers.Add("contest enrollments");
            }
            else if (user.RoleID == Role.Trainer)
            {
                var trainerIds = _dbContext.Trainers.Where(t => t.UserId == user.Id).Select(t => (int?)t.Id);
                if (await _dbContext.Groups.AnyAsync(g => trainerIds.Contains(g.TrainerId)))
                    blockers.Add("groups they lead");
                if (await _dbContext.Contests.AnyAsync(c => trainerIds.Contains(c.TrainerId)))
                    blockers.Add("contests they created");
                if (await _dbContext.Problems.AnyAsync(p => trainerIds.Contains(p.TrainerID)))
                    blockers.Add("problems they created");
            }

            if (blockers.Count > 0)
                throw new AppException(
                    "ROLE_CHANGE_BLOCKED",
                    "This user's role cannot be changed because the account has " + string.Join(", ", blockers) + ".",
                    StatusCodes.Status409Conflict);
        }

        private async Task<User> ApplyProfileUpdate(int id, UpdateUserDTO userDTO)
        {
            var existingUser = await _dbContext.Users.FirstOrDefaultAsync(u => u.Id == id);

            if (existingUser == null)
                throw new AppException("USER_NOT_FOUND", $"User with ID {id} not found", StatusCodes.Status404NotFound);

            if (existingUser.UserName != userDTO.UserName)
            {
                var usernameExists = await _dbContext.Users
                    .AnyAsync(u => u.UserName == userDTO.UserName && u.Id != id);
                if (usernameExists)
                    throw new AppException("USERNAME_EXISTS", $"Username '{userDTO.UserName}' is already taken", StatusCodes.Status409Conflict);
            }

            if (existingUser.Email != userDTO.Email &&
                await _dbContext.Users.AnyAsync(u => u.Email == userDTO.Email && u.Id != id))
                throw new AppException("EMAIL_EXISTS", $"Email '{userDTO.Email}' is already in use", StatusCodes.Status409Conflict);

            var newEmail = (userDTO.Email ?? string.Empty).Trim();
            _emailChanged = !string.Equals(existingUser.Email, newEmail, StringComparison.OrdinalIgnoreCase);
            if (_emailChanged)
            {
                var neverProven = existingUser.EmailVerifiedAt == null && !existingUser.EmailVerificationExempt;
                if (!(neverProven && _currentUser.Role == "Admin"))
                    throw new AppException(
                        "EMAIL_CHANGE_UNAVAILABLE",
                        "The e-mail address cannot be changed here. Use the e-mail change request instead.",
                        StatusCodes.Status409Conflict);

                int corrected;
                try
                {
                    corrected = await _dbContext.Users
                        .Where(u => u.Id == id && u.EmailVerifiedAt == null && !u.EmailVerificationExempt)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, newEmail));
                }
                catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2601 or 2627)
                {
                    throw new AppException("EMAIL_EXISTS", $"Email '{newEmail}' is already in use", StatusCodes.Status409Conflict);
                }
                if (corrected == 0)
                    throw new AppException(
                        "EMAIL_CHANGE_UNAVAILABLE",
                        "The e-mail address cannot be changed here. Use the e-mail change request instead.",
                        StatusCodes.Status409Conflict);

                _logger.LogInformation(
                    "Administrator {AdminId} corrected the unconfirmed e-mail address of account {UserId}.",
                    _currentUser.UserId, id);
            }

            existingUser.FirstName = userDTO.FirstName;
            existingUser.MiddleName = userDTO.MiddleName;
            existingUser.LastName = userDTO.LastName;
            existingUser.Email = newEmail;
            existingUser.UserName = userDTO.UserName;
            existingUser.PhoneNumber = await ResolvePhoneNumber(userDTO.PhoneNumber, id);
            existingUser.Gender = userDTO.Gender;
            existingUser.ProfileImageUrl = await ResolveProfileImageAsync(id, userDTO.ProfileImageUrl, existingUser.ProfileImageUrl);
            if (userDTO.Bio != null)
                existingUser.Bio = userDTO.Bio;
            existingUser.LastUpdatedAt = _time.GetUtcNow().UtcDateTime;

            return existingUser;
        }

        private async Task<string> ResolveProfileImageAsync(int targetUserId, string? submitted, string current)
        {
            if (submitted == null) return current;
            if (string.IsNullOrWhiteSpace(submitted)) return string.Empty;
            if (MIO.Infrastructure.Media.MediaService.IsUnchanged(submitted, current)) return current;
            if (targetUserId != _currentUser.UserId) throw NoProfileImageReplacement();
            return await _media.ResolveAsync(submitted, current, MediaAttachKind.Profile, _currentUser.UserId) ?? string.Empty;
        }

        private static AppException NoProfileImageReplacement() => new(
            "PROFILE_IMAGE_CHANGE_FORBIDDEN",
            "Only the account owner can set a profile image. An administrator can only remove it.",
            StatusCodes.Status403Forbidden);

        private static string NoProfileImageForSomeoneElse(string? submitted) =>
            string.IsNullOrWhiteSpace(submitted) ? string.Empty : throw NoProfileImageReplacement();

        public async Task RequestOwnEmailChangeAsync(string? newEmail, string? currentPassword)
        {
            var user = await _dbContext.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == _currentUser.UserId)
                       ?? throw new AppException("USER_NOT_FOUND", "User not found", StatusCodes.Status404NotFound);

            var matches = await PasswordHashGate.RunAsync(() =>
                Security.VerifyPasswordHash(currentPassword ?? string.Empty, user.PasswordHash, user.PasswordSalt));
            if (!matches)
                throw new AppException("INVALID_CREDENTIALS", "The current password is not correct", StatusCodes.Status400BadRequest);

            await _links.RequestEmailChangeAsync(user.Id, newEmail);
        }

        private bool _emailChanged;

        private async Task AfterProfileSavedAsync(User user)
        {
            if (!_emailChanged) return;
            _emailChanged = false;

            var awaitedActivation = await _dbContext.UserTokens
                .Where(t => t.UserId == user.Id && t.Purpose != UserTokenPurpose.PasswordReset)
                .OrderByDescending(t => t.Id)
                .Select(t => t.Purpose)
                .FirstOrDefaultAsync() == UserTokenPurpose.AccountActivation;

            await _dbContext.UserTokens
                .Where(t => t.UserId == user.Id && t.UsedAt == null && t.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)_time.GetUtcNow().UtcDateTime));

            if (!user.IsActive)
                return;

            if (awaitedActivation)
                await _links.SendActivationAsync(user);
            else
                await _links.SendVerificationAsync(user);
        }

        public Task<UserResponseDTO?> GetCurrentUserService()
            => GetUserByIDService(_currentUser.UserId);

        public async Task<User?> UpdateCurrentUserService(UpdateUserDTO userDTO)
        {
            User user;
            await using (var transaction = await _media.BeginOwnerWriteAsync(_currentUser.UserId))
            {
                user = await ApplyProfileUpdate(_currentUser.UserId, userDTO);
                await SaveUserChangesAsync();
                if (transaction != null) await transaction.CommitAsync();
            }
            await AfterProfileSavedAsync(user);
            return user;
        }

        private async Task EnsureNoProtectedHistoryAsync(int userId)
        {
            var hasHistory = await _dbContext.Database.SqlQuery<int>($@"
SELECT CASE WHEN
    EXISTS (SELECT 1 FROM ProblemStudents ps WITH (UPDLOCK, HOLDLOCK)
            WHERE ps.StudentId IN (SELECT st.Id FROM Students st WHERE st.UserId = {userId}))
 OR EXISTS (SELECT 1 FROM ContestStudents cs WITH (UPDLOCK, HOLDLOCK)
            WHERE cs.StudentId IN (SELECT st.Id FROM Students st WHERE st.UserId = {userId}))
 OR EXISTS (SELECT 1 FROM ProblemBankSubmissions b WITH (UPDLOCK, HOLDLOCK)
            WHERE b.StudentId IN (SELECT st.Id FROM Students st WHERE st.UserId = {userId}))
 OR EXISTS (SELECT 1 FROM GroupStudents gs WITH (UPDLOCK, HOLDLOCK)
            WHERE gs.StudentId IN (SELECT st.Id FROM Students st WHERE st.UserId = {userId}))
 OR EXISTS (SELECT 1 FROM ProblemComments pc WITH (UPDLOCK, HOLDLOCK)
            WHERE pc.UserId = {userId})
 OR EXISTS (SELECT 1 FROM Groups g WITH (UPDLOCK, HOLDLOCK)
            WHERE g.TrainerId IN (SELECT tr.Id FROM Trainers tr WHERE tr.UserId = {userId}))
 OR EXISTS (SELECT 1 FROM Contests c WITH (UPDLOCK, HOLDLOCK)
            WHERE c.TrainerId IN (SELECT tr.Id FROM Trainers tr WHERE tr.UserId = {userId}))
 OR EXISTS (SELECT 1 FROM Problems p WITH (UPDLOCK, HOLDLOCK)
            WHERE p.TrainerID IN (SELECT tr.Id FROM Trainers tr WHERE tr.UserId = {userId}))
THEN 1 ELSE 0 END AS [Value]").SingleAsync();
            if (hasHistory == 1)
                throw new AppException("ACCOUNT_HAS_HISTORY",
                    "This account has contest, group, problem, problem-bank or discussion history and cannot be permanently deleted. It can be deactivated instead.",
                    StatusCodes.Status409Conflict);
        }

        public async Task<User> DeleteUserService(int id)
        {
            var existingUser = await _dbContext.Users.FindAsync(id);

            if (existingUser == null)
                throw new AppException("USER_NOT_FOUND", $"User with ID {id} not found", StatusCodes.Status404NotFound);

            if (id == _currentUser.UserId)
                throw new AppException("CANNOT_DELETE_SELF", "You can't delete your own account", StatusCodes.Status400BadRequest);

            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            await AccountTokenService.LockAccountAsync(_dbContext, id);
            await _media.LockUserUploadsAsync(id);

            if (existingUser.RoleID == Role.Admin)
                await EnsureAnotherEffectiveAdminRemainsAsync(id);

            await EnsureNoProtectedHistoryAsync(id);

            await _dbContext.Trainers.Where(t => t.UserId == id).ExecuteDeleteAsync();

            await _dbContext.Students.Where(st => st.UserId == id).ExecuteDeleteAsync();

            await _dbContext.Gallery.Where(g => g.UploadedByID == id)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.UploadedByID, (int?)null));

            await _dbContext.Uploads.Where(u => u.OwnerUserId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.OwnerUserId, (int?)null));

            await _dbContext.UserTokens.Where(t => t.UserId == id).ExecuteDeleteAsync();
            await _dbContext.Users.Where(u => u.Id == id).ExecuteDeleteAsync();
            await transaction.CommitAsync();

            foreach (var entry in _dbContext.ChangeTracker.Entries().ToList())
            {
                if (entry.Entity is User u && u.Id == id ||
                    entry.Entity is Student st && st.UserId == id ||
                    entry.Entity is Trainer t && t.UserId == id)
                    entry.State = EntityState.Detached;
            }
            return existingUser;
        }
    }
}