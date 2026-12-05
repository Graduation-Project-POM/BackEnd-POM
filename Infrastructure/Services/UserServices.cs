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

        public UserServices(AppDbContext dbContext, ICurrentUserService currentUser, TimeProvider timeProvider,
                            AccountLinkService links)
        {
            _links = links;
            _dbContext = dbContext;
            _currentUser = currentUser;
            _time = timeProvider;
        }

        public async Task<CreatedUserResult> CreateUser(CreateUserDTO userDTO)
        {
            EnsureSupportedRole(userDTO.RoleID);
            userDTO.Email = userDTO.Email?.Trim() ?? string.Empty;

            var userName = await ResolveUserName(userDTO);
            var phoneNumber = await ResolvePhoneNumber(userDTO.PhoneNumber);

            // Without a password the account gets one nobody knows; its owner chooses the
            // real one through the activation link. With a password chosen by the
            // administrator, the owner has to replace it at first sign-in.
            var passwordSupplied = !string.IsNullOrEmpty(userDTO.Password);
            var password = passwordSupplied ? userDTO.Password! : Security.GenerateRandomPassword() + Guid.NewGuid().ToString("N");

            Security.CreatePasswordHash(password, out byte[] passwordHash, out byte[] passwordSalt);

            var user = new User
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
                ProfileImageUrl = userDTO.ProfileImageUrl,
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

            _dbContext.Users.Add(user);
            await SaveUserChangesAsync();
            await EnsureRoleProfile(user);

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
                throw new AppException("EMAIL_EXISTS", "Email is already in use", StatusCodes.Status409Conflict);

            if (!string.IsNullOrWhiteSpace(userDTO.UserName))
            {
                var requested = userDTO.UserName.Trim();
                if (await _dbContext.Users.AnyAsync(u => u.UserName == requested))
                    throw new AppException("USERNAME_EXISTS", "Username already exists", StatusCodes.Status409Conflict);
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
        private async Task EnsureRoleProfile(User user, bool accepted = true)
        {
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
                    IsAccepted = accepted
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

            // Public sign-up always supplies its own password; one is never generated
            // (or returned) here. Password generation exists only for admin-created accounts.
            if (string.IsNullOrWhiteSpace(userDTO.Password))
                throw new AppException("PASSWORD_REQUIRED", "A password is required to sign up", StatusCodes.Status400BadRequest);

            userDTO.Email = userDTO.Email?.Trim() ?? string.Empty;

            var userName = await ResolveUserName(userDTO);
            var phoneNumber = await ResolvePhoneNumber(userDTO.PhoneNumber);
            var password = userDTO.Password;

            Security.CreatePasswordHash(password, out byte[] passwordHash, out byte[] passwordSalt);

            var user = new User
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
                ProfileImageUrl = userDTO.ProfileImageUrl,
                IsActive = true,
                CreatedAt = _time.GetUtcNow().UtcDateTime,
                LastUpdatedAt = _time.GetUtcNow().UtcDateTime,
                RoleID = userDTO.RoleID
            };

            _dbContext.Users.Add(user);
            await SaveUserChangesAsync();
            // Public registration → first the address has to be confirmed, then an admin
            // approves on the Approvals page.
            await EnsureRoleProfile(user, accepted: false);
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
            var (hash, salt) = user != null ? (user.PasswordHash, user.PasswordSalt) : DecoyPassword.Value;
            var passwordMatches = await PasswordHashGate.RunAsync(() => Security.VerifyPasswordHash(request.Password, hash, salt));

            if (user == null || !passwordMatches)
                throw new AppException("INVALID_CREDENTIALS", "Invalid username or password", StatusCodes.Status401Unauthorized);

            // Only after the password is proven: deactivated, pending and incomplete accounts
            // are refused (one rule, see AccountAccess). A student or trainer without the
            // matching accepted profile is not let in.
            var denial = await AccountAccess.DenialAsync(_dbContext, user, StatusCodes.Status403Forbidden);
            if (denial != null)
                throw denial;

            return user;
        }

        // A real hash of a random password nobody knows; used only to spend the same time.
        private static readonly Lazy<(byte[] Hash, byte[] Salt)> DecoyPassword = new(() =>
        {
            Security.CreatePasswordHash(Security.GenerateRandomPassword(), out var hash, out var salt);
            return (hash, salt);
        });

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
            user.PasswordHash = hash;
            user.PasswordSalt = salt;
            user.MustChangePassword = false;
            user.LastUpdatedAt = _time.GetUtcNow().UtcDateTime;
            await _dbContext.SaveChangesAsync();
            await MIO2.Infrastructure.Services.SessionRevocation.RevokeAllAsync(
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
                userResponse.BasicStudent = new BasicStudentDTO
                {
                    Id = user.Student.Id,
                    City = user.Student.City,
                    GradeLevel = user.Student.GradeLevel,
                    JoinYear = user.Student.JoinYear,
                    NationalId = user.Student.NationalId,
                    ProblemSolved = user.Student.ProblemSolved,
                    SchoolName = user.Student.SchoolName,
                    Score = user.Student.Score
                };

            return userResponse;
        }

        // Student sign-up requests with their approval state, newest first. Each row
        // carries the role-profile id (used by the accept endpoints and profile
        // pages) and the user id (used by reject, which deletes the user).
        public async Task<IEnumerable<ApprovalResponseDTO>> GetApprovalsService()
        {
            var students = await _dbContext.Students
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
                .Where(t => !t.IsAccepted)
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

            return await _dbContext.Users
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
                            ProblemSolved = user.Student.ProblemSolved,
                            SchoolName = user.Student.SchoolName,
                            Score = user.Student.Score
                        }
                        : null
                })
                .ToListAsync();
        }

        public async Task<User?> UpdateUserService(int id, AdminUpdateUserDTO userDTO)
        {
            if (userDTO.RoleID.HasValue)
                EnsureSupportedRole(userDTO.RoleID.Value);

            // One transaction: the profile fields, the role, the new role's profile and the
            // revocation of the old sign-in either all apply or none does.
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();

            var existingUser = await ApplyProfileUpdate(id, userDTO);

            var roleChanged = userDTO.RoleID.HasValue && userDTO.RoleID.Value != existingUser.RoleID;
            var deactivated = userDTO.IsActive == false && existingUser.IsActive;
            if (id == _currentUser.UserId && (roleChanged || deactivated))
                throw new AppException("CANNOT_CHANGE_OWN_ACCESS", "You can't change your own role or deactivate your own account", StatusCodes.Status400BadRequest);

            if (roleChanged)
                await EnsureRoleCanChangeAsync(existingUser);

            if (userDTO.RoleID.HasValue)
                existingUser.RoleID = userDTO.RoleID.Value;
            if (userDTO.IsActive.HasValue)
                existingUser.IsActive = userDTO.IsActive.Value;

            var passwordChanged = !string.IsNullOrEmpty(userDTO.NewPassword);
            if (passwordChanged)
            {
                Security.CreatePasswordHash(userDTO.NewPassword!, out byte[] passwordHash, out byte[] passwordSalt);
                existingUser.PasswordHash = passwordHash;
                existingUser.PasswordSalt = passwordSalt;
                // The administrator knows this password, so its owner has to replace it.
                existingUser.MustChangePassword = true;
            }

            await SaveUserChangesAsync();

            // End every session so the new password / role / status takes effect at once:
            // the open sessions' access tokens stop working on their next request.
            if (passwordChanged || roleChanged || deactivated)
                await MIO2.Infrastructure.Services.SessionRevocation.RevokeAllAsync(
                    _dbContext, existingUser.Id,
                    roleChanged ? SessionRevocationReason.RoleChanged
                    : deactivated ? SessionRevocationReason.Deactivated
                    : SessionRevocationReason.PasswordChanged,
                    _time.GetUtcNow().UtcDateTime);


            await EnsureRoleProfile(existingUser);
            await AfterProfileSavedAsync(existingUser);

            await transaction.CommitAsync();
            return existingUser;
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
                existingUser.EmailVerifiedAt = null;

            existingUser.FirstName = userDTO.FirstName;
            existingUser.MiddleName = userDTO.MiddleName;
            existingUser.LastName = userDTO.LastName;
            existingUser.Email = newEmail;
            existingUser.UserName = userDTO.UserName;
            existingUser.PhoneNumber = await ResolvePhoneNumber(userDTO.PhoneNumber, id);
            existingUser.Gender = userDTO.Gender;
            existingUser.ProfileImageUrl = userDTO.ProfileImageUrl;
            // The admin form has no bio field; null means "keep", "" clears it.
            if (userDTO.Bio != null)
                existingUser.Bio = userDTO.Bio;
            existingUser.LastUpdatedAt = _time.GetUtcNow().UtcDateTime;

            return existingUser;
        }

        private bool _emailChanged;

        // After an address change is saved: links sent to the old address are cancelled,
        // and an account that now needs verification is sent a link at the new one.
        private async Task AfterProfileSavedAsync(User user)
        {
            if (!_emailChanged) return;
            _emailChanged = false;

            await _dbContext.UserTokens
                .Where(t => t.UserId == user.Id && t.UsedAt == null && t.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)_time.GetUtcNow().UtcDateTime));

            if (!user.EmailVerificationExempt)
                await _links.SendVerificationAsync(user);
        }

        public Task<UserResponseDTO?> GetCurrentUserService()
            => GetUserByIDService(_currentUser.UserId);

        public async Task<User?> UpdateCurrentUserService(UpdateUserDTO userDTO)
        {
            var user = await ApplyProfileUpdate(_currentUser.UserId, userDTO);
            await SaveUserChangesAsync();
            await AfterProfileSavedAsync(user);
            return user;
        }

        public async Task<User?> DeleteUserService(int id)
        {
            var existingUser = await _dbContext.Users.FindAsync(id);

            if (existingUser == null)
                throw new AppException("USER_NOT_FOUND", $"User with ID {id} not found", StatusCodes.Status404NotFound);

            if (id == _currentUser.UserId)
                throw new AppException("CANNOT_DELETE_SELF", "You can't delete your own account", StatusCodes.Status400BadRequest);

            // Users, Trainers, Students, comments and gallery rows use NO ACTION
            // foreign keys, so dependents must be cleared first, all-or-nothing.
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();

            // Trainer: keep the problems/groups/contests they created, just unowned.
            var trainerIds = _dbContext.Trainers.Where(t => t.UserId == id).Select(t => (int?)t.Id);
            await _dbContext.Problems.Where(p => trainerIds.Contains(p.TrainerID))
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.TrainerID, (int?)null));
            await _dbContext.Groups.Where(g => trainerIds.Contains(g.TrainerId))
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.TrainerId, (int?)null));
            await _dbContext.Contests.Where(c => trainerIds.Contains(c.TrainerId))
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.TrainerId, (int?)null));
            await _dbContext.Trainers.Where(t => t.UserId == id).ExecuteDeleteAsync();

            // Student: contest/group/problem rows cascade in the database;
            // bank submissions don't.
            var studentIds = _dbContext.Students.Where(st => st.UserId == id).Select(st => st.Id);
            await _dbContext.ProblemBankSubmissions.Where(b => studentIds.Contains(b.StudentId)).ExecuteDeleteAsync();
            await _dbContext.Students.Where(st => st.UserId == id).ExecuteDeleteAsync();

            // Same rule as deleting a discussion comment: replies go with their
            // top-level comment (replies are only ever one level deep).
            var commentIds = _dbContext.ProblemComments.Where(c => c.UserId == id).Select(c => (int?)c.Id);
            await _dbContext.ProblemComments.Where(c => commentIds.Contains(c.ParentCommentId)).ExecuteDeleteAsync();
            await _dbContext.ProblemComments.Where(c => c.UserId == id).ExecuteDeleteAsync();

            await _dbContext.Gallery.Where(g => g.UploadedByID == id).ExecuteDeleteAsync();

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