using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>
/// The single rule for "may this account use the platform right now". It fails closed:
/// anything that is not positively allowed is refused.
///  - the account must be active;
///  - its e-mail address must be verified, or the account must hold the legacy exemption;
///  - its role must be one of the supported roles;
///  - a student or trainer must have the matching profile, and that profile must be accepted.
/// A missing profile is never repaired here: no profile is created on the fly.
/// </summary>
public static class AccountAccess
{
    public const string Inactive = "ACCOUNT_INACTIVE";
    public const string Pending = "ACCOUNT_PENDING";
    public const string Incomplete = "ACCOUNT_INCOMPLETE";
    public const string Unverified = "ACCOUNT_UNVERIFIED";

    /// <summary>Null when the account may be used; otherwise the reason as an API error.</summary>
    public static async Task<AppException?> DenialAsync(AppDbContext db, User user, int statusCode)
    {
        if (!user.IsActive)
            return new AppException(Inactive, "Your account has been deactivated", statusCode);

        // The e-mail address must have been proven through a link, unless the account
        // predates verification (exempt). Being created or approved by an administrator
        // proves nothing about the address.
        if (user.EmailVerifiedAt == null && !user.EmailVerificationExempt)
            return new AppException(
                Unverified,
                "Please confirm your e-mail address first. Use the link we sent you, or request a new one.",
                statusCode);

        bool? accepted;
        switch (user.RoleID)
        {
            case Role.Admin:
                return null;
            case Role.Student:
                accepted = await db.Students.Where(s => s.UserId == user.Id).Select(s => (bool?)s.IsAccepted).FirstOrDefaultAsync();
                break;
            case Role.Trainer:
                accepted = await db.Trainers.Where(t => t.UserId == user.Id).Select(t => (bool?)t.IsAccepted).FirstOrDefaultAsync();
                break;
            default:
                return IncompleteAccount(statusCode);
        }

        return accepted switch
        {
            null => IncompleteAccount(statusCode),
            false => new AppException(Pending, "Your account is pending admin approval", statusCode),
            true => null,
        };
    }

    public static AppException IncompleteAccount(int statusCode = StatusCodes.Status403Forbidden) =>
        new(Incomplete,
            "Your account is not set up completely. Please contact an administrator.",
            statusCode);
}
