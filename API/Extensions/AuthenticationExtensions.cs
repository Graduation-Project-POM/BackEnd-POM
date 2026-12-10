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
                    OnTokenValidated = async context =>
                    {
                        var subject = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                        if (!int.TryParse(subject, out var userId))
                        {
                            context.Fail("Token has no valid user id.");
                            return;
                        }

                        if (!Guid.TryParseExact(context.Principal?.FindFirstValue(MIO.Infrastructure.Services.AuthService.SessionClaim), "N", out var sessionId))
                        {
                            context.Fail(SessionEnded);
                            return;
                        }

                        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                        var session = await OpenSession(db, userId, sessionId, timeProvider.GetUtcNow().UtcDateTime);
                        var role = session?.Role;
                        if (session == null)
                        {
                            context.Fail(await ActiveUserRole(db, userId) == null ? AccountInactive : SessionEnded);
                            return;
                        }

                        if (context.Principal?.FindFirstValue(ClaimTypes.Role) != role!.Value.ToString())
                        {
                            context.Fail("The role in this token is out of date.");
                            return;
                        }

                        if (session.MustChangePassword)
                            context.HttpContext.Items[PasswordChangeRequiredItem] = true;
                    },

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
