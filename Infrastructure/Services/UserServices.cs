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
            // OD-72: an administrator cannot choose another person's profile image.
            var profileImage = NoProfileImageForSomeoneElse(userDTO.ProfileImageUrl);
            userDTO.Email = userDTO.Email?.Trim() ?? string.Empty;

            var userName = await ResolveUserName(userDTO);
            var phoneNumber = await ResolvePhoneNumber(userDTO.PhoneNumber);

            // Without a password the account gets one nobody knows; its owner chooses the
            // real one through the activation link. With a password chosen by the
            // administrator, the owner has to replace it at first sign-in.
            var passwordSupplied = !string.IsNullOrEmpty(userDTO.Password);
            var password = passwordSupplied ? userDTO.Password! : Security.GenerateRandomPassword() + Guid.NewGuid().ToString("N");

            var (passwordHash, passwordSalt) = await PasswordHashGate.RunAsync(() =>
            {
                Security.CreatePasswordHash(password, out byte[] h, out byte[] s);
                return (h, s);
            });

            // BUG-09 R1: the account and its role profile are created in one transaction, so a
            // failure never leaves an account without its profile. The checks above cannot stop
            // two simultaneous requests; the unique indexes do, and the rejection is reported as
            // the matching conflict (EMAIL_EXISTS, PHONE_EXISTS, USERNAME_EXISTS). A generated
            // username that another request took a moment ago is generated again under the same
            // rule (next free suffix), a bounded number of times. Other failures are not conflicts.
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
                    // Created by an administrator, but that proves nothing about the e-mail
                    // address: the account cannot be used until its owner confirms it.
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
                        userName = await ResolveUserName(userDTO);   // also reports an address taken meanwhile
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

        // Normalized phone number, or null when none was given. Every account's
        // phone number must be unique; exceptUserId skips the account being edited.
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

        // BUG-09 R1: how often a generated username is generated again after another request
        // took it at the same moment (each attempt sees the other request's committed name).
        private const int MaxGeneratedUserNameAttempts = 5;

        // SaveChanges for writes that set a phone number. The pre-check above
        // can't stop two simultaneous requests for the same number; the unique
        // index does, and this turns that rejection into the same friendly error.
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

        // Use the supplied username if any (public sign-up); otherwise generate
        // a unique one from the user's name, e.g. "john.smith", "john.smith2".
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

        // Ensure a user with the Student/Trainer role has the matching entity row,
        // so they appear in GET /Student and GET /Trainer (and can join groups).
        // accepted: admin-created accounts are accepted immediately; public
        // self-registrations start pending so an admin approves them.
        private async Task EnsureRoleProfile(User user, bool accepted = true, bool acceptExisting = false)
        {
            // Only when the ROLE was just changed to this one: a profile left from an earlier
            // time in the role is used again (it is never deleted), and the administrator's
            // role change decides its state, as for a new profile. An ordinary edit must
            // never touch the approval state of an existing profile.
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
                    JoinYear = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime)   // UTC date (BUG-20)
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

        // Public sign-up is for students only. Trainer and admin accounts are
        // created by an admin, so the public form can never request those roles.
        public async Task<CreatedUserResult> RegisterUser(CreateUserDTO userDTO)
        {
            if (userDTO.RoleID != Role.Student)
                throw new AppException("INVALID_ROLE", "Only students can sign up", StatusCodes.Status400BadRequest);

            // An anonymous registration has no uploads to refer to. Checked first, before
            // anything that depends on the e-mail address, so the answer never differs
            // between a new and an existing address (OD-59).
            if (!string.IsNullOrWhiteSpace(userDTO.ProfileImageUrl))
                throw MIO.Infrastructure.Media.MediaService.InvalidReference();

            // Public sign-up always supplies its own password; one is never generated
            // (or returned) here. Password generation exists only for admin-created accounts.
            if (string.IsNullOrWhiteSpace(userDTO.Password))
                throw new AppException("PASSWORD_REQUIRED", "A password is required to sign up", StatusCodes.Status400BadRequest);

            userDTO.Email = userDTO.Email?.Trim() ?? string.Empty;

            // OD-59. Order of the checks is fixed:
            //  1. A requested username that is taken is reported explicitly — whatever the
            //     e-mail address and phone number are, so this answer says nothing about them.
            //  2. An e-mail address or phone number that already belongs to an account gives
            //     the same answer as a successful registration. No account is created, nothing
            //     about the existing account changes, and its owner is told by e-mail.
            if (!string.IsNullOrWhiteSpace(userDTO.UserName) &&
                await _dbContext.Users.AnyAsync(u => u.UserName == userDTO.UserName.Trim()))
                throw new AppException("USERNAME_EXISTS", "Username already exists", StatusCodes.Status409Conflict);

            // The password is hashed before looking at the e-mail address or phone number,
            // so both outcomes cost the same expensive step.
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
                // Another request registered this address a moment ago, after the check
                // above. Same generic answer; this must never surface as "address taken".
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

                // BUG-09 R1: the account and its (pending) profile are created together or not at all.
                await using var transaction = await _dbContext.Database.BeginTransactionAsync();
                try
                {
                    _dbContext.Users.Add(user);
                    await _dbContext.SaveChangesAsync();
                    // Public registration → first the address has to be confirmed, then an admin
                    // approves on the Approvals page.
                    await EnsureRoleProfile(user, accepted: false);
                    await transaction.CommitAsync();
                    break;
                }
                catch (DbUpdateException ex) when (UniqueViolations.Any(ex))
                {
                    // Two requests for the same address, phone number or name at the same moment:
                    // the unique indexes let exactly one through. The other one gets the generic
                    // answer as well — except a generated username that another request took a
                    // moment ago, which is generated again (bounded). Only uniqueness conflicts are
                    // treated this way; any other failure is not hidden behind the generic answer.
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
            // Surrounding whitespace never matters; letter case is ignored by the database.
            var userName = (request.UserName ?? string.Empty).Trim();
            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.UserName == userName);

            // An unknown name costs the same password hash as a known one, so the time
            // the answer takes does not reveal which names exist.
            var (hash, salt) = user != null ? (user.PasswordHash, user.PasswordSalt) : await DecoyPassword.Value;
            var passwordMatches = await PasswordHashGate.RunAsync(() => Security.VerifyPasswordHash(request.Password, hash, salt));

            // OD-63: an account that has never confirmed its e-mail address answers exactly
            // like a wrong name or password — same status, code and text, and it is counted
            // as a failed attempt by the caller like any other. Otherwise anyone could
            // register with someone's address and then sign in with the name and password
            // they chose, to see whether an account was created.
            var neverVerified = user != null && user.EmailVerifiedAt == null && !user.EmailVerificationExempt;
            if (user == null || !passwordMatches || neverVerified)
                throw new AppException("INVALID_CREDENTIALS", SignInFailedMessage, StatusCodes.Status401Unauthorized);

            // Only after the password is proven: deactivated, pending and incomplete accounts
            // are refused (one rule, see AccountAccess). A student or trainer without the
            // matching accepted profile is not let in.
            var denial = await AccountAccess.DenialAsync(_dbContext, user, StatusCodes.Status403Forbidden);
            if (denial != null)
                throw denial;

            return user;
        }

        // A real hash of a random password nobody knows; used only to spend the same time.
        // Computed once, inside the hashing gate (PERF-04).
        private static readonly Lazy<Task<(byte[] Hash, byte[] Salt)>> DecoyPassword = new(() =>
            PasswordHashGate.RunAsync(() =>
            {
                Security.CreatePasswordHash(Security.GenerateRandomPassword(), out var hash, out var salt);
                return (hash, salt);
            }));

        /// <summary>
        /// The signed-in user changes their own password. The current password must be
        /// given. Every other session of the account is ended; the one making the change
        /// stays signed in.
        /// </summary>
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
            // Same lock as "using an e-mailed link", so the two never deadlock on the account.
            await AccountTokenService.LockAccountAsync(_dbContext, user.Id);
            user.PasswordHash = hash;
            user.PasswordSalt = salt;
            user.MustChangePassword = false;
            user.LastUpdatedAt = _time.GetUtcNow().UtcDateTime;
            await _dbContext.SaveChangesAsync();
            await RevokeRecoveryLinksAsync(user.Id);
            await MIO.Infrastructure.Services.SessionRevocation.RevokeAllAsync(
                _dbContext, user.Id, SessionRevocationReason.PasswordChanged, _time.GetUtcNow().UtcDateTime, keepSessionId);
            await transaction.CommitAsync();
        }

        /// <summary>
        /// The password has just changed, so a recovery link asked for earlier is not needed
        /// any more and must not be able to replace the new password.
        /// </summary>
        private Task RevokeRecoveryLinksAsync(int userId)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            return _dbContext.UserTokens
                .Where(t => t.UserId == userId && t.Purpose == UserTokenPurpose.PasswordReset && t.UsedAt == null && t.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)now));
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
                RoleID = user.RoleID,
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

        /// <summary>
        /// Completes the statistics of student blocks from the one definition in
        /// <see cref="StudentStatistics"/>: expects TotalSolved and TotalPoints taken from the
        /// stored counters, adds the Bank/Contest breakdown, the aliases and the rank (0 when
        /// outside the ranking pool). A constant number of queries for any number of blocks.
        /// These responses go to an administrator or to the account itself only.
        /// </summary>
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

        // Student sign-up requests with their approval state, newest first. Each row
        // carries the role-profile id (used by the accept endpoints and profile
        // pages) and the user id (used by reject, which deletes the user).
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

            // Trainers are created by an admin (already accepted), so only list
            // any still-pending trainer requests left from older self sign-ups.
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
                    RoleID = user.RoleID,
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

            // One transaction: the profile fields, the role, the new role's profile and the
            // revocation of the old sign-in either all apply or none does.
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            // Same lock as "using an e-mailed link", so the two never deadlock on the account.
            await AccountTokenService.LockAccountAsync(_dbContext, id);

            var existingUser = await ApplyProfileUpdate(id, userDTO);

            var roleChanged = userDTO.RoleID.HasValue && userDTO.RoleID.Value != existingUser.RoleID;
            var deactivated = userDTO.IsActive == false && existingUser.IsActive;
            if (id == _currentUser.UserId && (roleChanged || deactivated))
                throw new AppException("CANNOT_CHANGE_OWN_ACCESS", "You can't change your own role or deactivate your own account", StatusCodes.Status400BadRequest);

            if (roleChanged)
                await EnsureRoleCanChangeAsync(existingUser);

            // An administrator account is being demoted or deactivated: at least one other
            // effective administrator has to remain (OD-53).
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
                // The administrator knows this password, so its owner has to replace it.
                existingUser.MustChangePassword = true;
            }

            await SaveUserChangesAsync();
            if (passwordChanged)
                await RevokeRecoveryLinksAsync(existingUser.Id);

            // End every session so the new password / role / status takes effect at once:
            // the open sessions' access tokens stop working on their next request.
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

        /// <summary>
        /// OD-53. An "effective" administrator can actually sign in and act: the role is
        /// Admin, the account is active, and its e-mail address is verified or exempt.
        /// Demoting, deactivating or deleting an administrator is refused unless another
        /// effective administrator remains afterwards.
        ///
        /// Must be called inside a transaction. All such operations take the same exclusive
        /// lock first, so two administrators removing each other at the same moment are
        /// handled one after the other and the second one is refused.
        /// </summary>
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

            // The request was authorized when it arrived. While it waited for the lock the
            // acting administrator may have been demoted or deactivated by someone else.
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

        /// <summary>
        /// A role can change only while nothing depends on the current one (OD-30). Nothing
        /// is deleted or detached to make a change possible; the request is refused instead.
        /// See ROLE_CHANGE_DEPENDENCY_MATRIX.md.
        /// </summary>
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

        // Profile fields shared by the admin edit and PUT /User/me. Not saved yet.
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

            // A new address has not been proven by anyone. A verified account goes back to
            // "awaiting verification" (and gets a link at the new address after saving);
            // an exempt legacy account stays exempt, as before.
            var newEmail = (userDTO.Email ?? string.Empty).Trim();
            _emailChanged = !string.Equals(existingUser.Email, newEmail, StringComparison.OrdinalIgnoreCase);
            if (_emailChanged)
            {
                // OD-57: the address of an account in use (verified or exempt) is never
                // replaced by a profile edit. It changes only through "request → confirm at the
                // new address" (POST /User/me/email-change, POST /User/{id}/email-change).
                //
                // OD-64: an account that has never proven its address (awaiting verification
                // or activation) has nothing to protect: an administrator may correct a
                // mistyped address. The corrected address is not verified by this, and the
                // link is sent again to it.
                var neverProven = existingUser.EmailVerifiedAt == null && !existingUser.EmailVerificationExempt;
                if (!(neverProven && _currentUser.Role == "Admin"))
                    throw new AppException(
                        "EMAIL_CHANGE_UNAVAILABLE",
                        "The e-mail address cannot be changed here. Use the e-mail change request instead.",
                        StatusCodes.Status409Conflict);

                // The correction is applied only if the account is STILL unproven at this
                // moment. If its owner confirms the old address at the same time, one of the
                // two wins cleanly: either this statement changes nothing and the correction
                // is refused, or the old link no longer matches the address.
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

                // Recorded with ids only: no address and no token.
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
            // The admin form has no bio field; null means "keep", "" clears it.
            if (userDTO.Bio != null)
                existingUser.Bio = userDTO.Bio;
            existingUser.LastUpdatedAt = _time.GetUtcNow().UtcDateTime;

            return existingUser;
        }

        /// <summary>
        /// Profile image rules (OD-27, OD-72). null keeps the current image; "" clears it (the
        /// file itself is never deleted); the current value or a link of it keeps it. Only
        /// the account owner may set a new image, using an upload of their own with the
        /// profile purpose. An administrator may clear another person's image but not
        /// replace it. Nobody else reaches this (only administrators edit other accounts).
        /// </summary>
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

        /// <summary>
        /// OD-57, step 1 for the owner: asks for a change of their own address. The current
        /// password has to be given again. Nothing changes until the new address is confirmed.
        /// </summary>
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

        // After an address change is saved: links sent to the old address are cancelled,
        // and an account that now needs verification is sent a link at the new one.
        private async Task AfterProfileSavedAsync(User user)
        {
            if (!_emailChanged) return;
            _emailChanged = false;

            // Only reached for an account that never proved its address (see ApplyProfileUpdate).
            // The link it was waiting for is sent again, of the same kind, to the corrected address.
            var awaitedActivation = await _dbContext.UserTokens
                .Where(t => t.UserId == user.Id && t.Purpose != UserTokenPurpose.PasswordReset)
                .OrderByDescending(t => t.Id)
                .Select(t => t.Purpose)
                .FirstOrDefaultAsync() == UserTokenPurpose.AccountActivation;

            await _dbContext.UserTokens
                .Where(t => t.UserId == user.Id && t.UsedAt == null && t.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)_time.GetUtcNow().UtcDateTime));

            // A deactivated account is corrected too, but gets no new link while deactivated.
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
            // Serialized with the deletion of this account (OD-75d): no half-applied profile write.
            await using (var transaction = await _media.BeginOwnerWriteAsync(_currentUser.UserId))
            {
                user = await ApplyProfileUpdate(_currentUser.UserId, userDTO);
                await SaveUserChangesAsync();
                if (transaction != null) await transaction.CommitAsync();
            }
            await AfterProfileSavedAsync(user);
            return user;
        }

        /// <summary>
        /// OD-15 Option A (approved), BR-09 / D-06. An account is never permanently deleted while
        /// any of its records is protected history, whatever the state of the contest or group
        /// (running, ended, cancelled, archived) and whatever the account's current role (also
        /// under a student profile left from an earlier role):
        /// contest submissions and solutions with their grades and feedback (ProblemStudents),
        /// contest participation including legacy rows (ContestStudents), problem-bank
        /// submissions including drafts (ProblemBankSubmissions), comments and replies written by
        /// the account (ProblemComments) and group memberships (GroupStudents).
        /// Trainer side (owner decision 2026-12-09, same rule for trainers and students): groups,
        /// contests and problems owned by a trainer profile of the account — archived groups,
        /// cancelled or archived contests, soft-deleted problems and problem versions included,
        /// also under a trainer profile left from an earlier role. Such an account is deactivated
        /// instead; ownership is never cleared.
        /// The check runs inside the deletion transaction, under the account lock and the
        /// per-account write lock that every creator of such records also takes; the range locks
        /// additionally keep any other writer from inserting a row before the commit. A refused
        /// deletion has changed nothing. Uploads and gallery records never block (OD-75d, OD-77).
        /// </summary>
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

            // Users, Trainers, Students, comments, gallery rows and uploads use NO ACTION
            // foreign keys, so dependents must be cleared first, all-or-nothing.
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            await AccountTokenService.LockAccountAsync(_dbContext, id);
            // Same lock as upload creation for this account: an upload either finishes before
            // the deletion (and is then disowned below) or starts after it and is refused.
            await _media.LockUserUploadsAsync(id);

            if (existingUser.RoleID == Role.Admin)
                await EnsureAnotherEffectiveAdminRemainsAsync(id);

            await EnsureNoProtectedHistoryAsync(id);

            // Trainer profile(s): only empty ones reach this point (no groups, contests or problems
            // — checked above under lock). Ownership is never cleared any more; the foreign keys
            // are NO ACTION/RESTRICT, so a row the check had missed aborts the whole transaction.
            await _dbContext.Trainers.Where(t => t.UserId == id).ExecuteDeleteAsync();

            // Student profile(s): only empty ones reach this point (no submissions, participation,
            // bank submissions or memberships — checked above under lock), so nothing cascades.
            // Nothing protected is deleted explicitly any more: bank submissions and comments
            // keep NO ACTION foreign keys, so a row the check had missed would abort the whole
            // transaction instead of being erased.
            await _dbContext.Students.Where(st => st.UserId == id).ExecuteDeleteAsync();

            // OD-77: gallery records survive their administrator's account. Only the live
            // relationship is cleared; AddedByUserId, publication state and audit stay.
            await _dbContext.Gallery.Where(g => g.UploadedByID == id)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.UploadedByID, (int?)null));

            // OD-75: upload records and files are kept; current ownership is cleared (never
            // transferred). UploadedByUserId keeps who uploaded them, for audit only.
            await _dbContext.Uploads.Where(u => u.OwnerUserId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.OwnerUserId, (int?)null));

            // Link tokens have no cascade on purpose; they are removed here, explicitly.
            await _dbContext.UserTokens.Where(t => t.UserId == id).ExecuteDeleteAsync();
            await _dbContext.Users.Where(u => u.Id == id).ExecuteDeleteAsync();
            await transaction.CommitAsync();

            // The bulk deletes bypass the change tracker; drop any stale copies
            // (callers like DeleteStudentService load the profile first) so a
            // later SaveChanges on this context doesn't act on deleted rows.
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