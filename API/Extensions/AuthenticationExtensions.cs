using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MIO.Core.Settings;
using MIO.Infrastructure;
using System.Security.Claims;
using System.Text;

namespace MIO.API.Extensions;

public static class AuthenticationExtensions
{
    private const string AccountInactive = "ACCOUNT_INACTIVE";
    private const string SessionEnded = "SESSION_ENDED";

    // The session named in the token must still be open, belong to that user, and the
    // account must be active. One indexed lookup per request; returns the current role.
    public const string PasswordChangeRequiredItem = "pmo:password-change-required";

    public sealed class SessionCheck
    {
        public MIO.Core.Enums.Role Role { get; set; }
        public bool MustChangePassword { get; set; }
    }

    private static readonly Func<AppDbContext, int, Guid, DateTime, Task<SessionCheck?>> OpenSession =
        EF.CompileAsyncQuery((AppDbContext db, int userId, Guid sessionId, DateTime now) =>
            db.UserSessions
                .Where(s => s.Id == sessionId && s.UserId == userId && s.RevokedAt == null && s.ExpiresAt > now && s.User.IsActive)
                .Select(s => new SessionCheck { Role = s.User.RoleID, MustChangePassword = s.User.MustChangePassword })
                .FirstOrDefault());

    // Primary-key seek that reads a single bit. Compiled once so the per-request
    // cost is just the round trip. Deleted users count as inactive.
    private static readonly Func<AppDbContext, int, Task<MIO.Core.Enums.Role?>> ActiveUserRole =
        EF.CompileAsyncQuery((AppDbContext db, int userId) =>
            db.Users.Where(u => u.Id == userId && u.IsActive)
                .Select(u => (MIO.Core.Enums.Role?)u.RoleID)
                .FirstOrDefault());

    public static IServiceCollection AddJwtAuthentication(this IServiceCollection services)
    {
        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer();

        // Configured from the final configuration (JwtOptions) and the application
        // clock, both resolved from the container when the options are first needed.
        services
            .AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<JwtOptions, TimeProvider>((options, jwtOptions, timeProvider) =>
            {
                options.SaveToken = true;

                options.TokenValidationParameters =
                    new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = jwtOptions.Issuer,

                        ValidateAudience = true,
                        ValidAudience = jwtOptions.Audience,

                        ValidateIssuerSigningKey = true,

                        IssuerSigningKey =
                            new SymmetricSecurityKey(
                                Encoding.UTF8.GetBytes(jwtOptions.signingkey)),
                        ValidateLifetime = true,
                        RequireExpirationTime = true,
                        ClockSkew = TimeSpan.Zero,

                        // Same rule as the default validator with zero clock skew,
                        // measured on the application clock (TimeProvider).
                        LifetimeValidator = (notBefore, expires, _, _) =>
                        {
                            var now = timeProvider.GetUtcNow().UtcDateTime;
                            return expires.HasValue
                                   && expires.Value > now
                                   && (!notBefore.HasValue || notBefore.Value <= now);
                        }
                    };

                options.Events = new JwtBearerEvents
                {
                    // Runs on every request carrying a valid token, before any
                    // [Authorize] check, so deactivation takes effect immediately
                    // instead of when the access token expires. Checked live
                    // (no cache) so there is no window where it's stale.
                    OnTokenValidated = async context =>
                    {
                        var subject = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                        if (!int.TryParse(subject, out var userId))
                        {
                            context.Fail("Token has no valid user id.");
                            return;
                        }

                        // Every access token names the session it was issued for. A token
                        // without one predates device sessions and is no longer accepted.
                        if (!Guid.TryParseExact(context.Principal?.FindFirstValue(MIO2.Infrastructure.Services.AuthService.SessionClaim), "N", out var sessionId))
                        {
                            context.Fail(SessionEnded);
                            return;
                        }

                        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                        var session = await OpenSession(db, userId, sessionId, timeProvider.GetUtcNow().UtcDateTime);
                        var role = session?.Role;
                        if (session == null)
                        {
                            // Tell a deactivated account apart from an ended session.
                            context.Fail(await ActiveUserRole(db, userId) == null ? AccountInactive : SessionEnded);
                            return;
                        }

                        // A token keeps the role it was issued with. Once the account's
                        // role has changed, that token is worthless.
                        if (context.Principal?.FindFirstValue(ClaimTypes.Role) != role!.Value.ToString())
                        {
                            context.Fail("The role in this token is out of date.");
                            return;
                        }

                        // Picked up by the middleware in Program.cs, which lets such a user
                        // reach only the few endpoints needed to change the password.
                        if (session.MustChangePassword)
                            context.HttpContext.Items[PasswordChangeRequiredItem] = true;
                    },

                    // Give the inactive case the API's usual error shape so the
                    // client can tell it apart from an expired/invalid token.
                    OnChallenge = async context =>
                    {
                        var reason = context.AuthenticateFailure?.Message;
                        if (reason != AccountInactive && reason != SessionEnded)
                            return;

                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsJsonAsync(new
                        {
                            status = StatusCodes.Status401Unauthorized,
                            code = reason,
                            message = reason == AccountInactive
                                ? "Your account has been deactivated"
                                : "This session has ended. Please sign in again."
                        });
                    }
                };
            });

        return services;
    }
}
