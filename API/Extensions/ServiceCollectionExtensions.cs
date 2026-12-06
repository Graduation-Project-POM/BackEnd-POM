using Microsoft.AspNetCore.Authorization;
using MIO.Core.Settings;
using MIO.Core.Interfaces;
using MIO.Infrastructure.Services;
using MIO2.API.Authorization;
using MIO2.API.Authorization.Trainer;
using MIO2.API.Authorization.Contest;
using MIO2.Core.Interfaces;
using MIO2.Infrastructure.Events;
using MIO2.Infrastructure.Services;

namespace MIO.API.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddApplicationServices(
        this IServiceCollection services, IConfiguration configuration)
    {
        
        
        // Settings objects are built from the final configuration the first time
        // they are needed (start-up validation reports missing values up front).
        services.AddSingleton(sp =>
            sp.GetRequiredService<IConfiguration>().GetSection("Jwt").Get<JwtOptions>()
            ?? throw new InvalidOperationException("Missing 'Jwt' configuration section."));
        services.AddSingleton(sp =>
            sp.GetRequiredService<IConfiguration>().GetSection("Email").Get<EmailSettings>()
            ?? new EmailSettings());

        // Application clock. Business code reads the time from here so that tests
        // can control it.
        services.AddSingleton(TimeProvider.System);
        services.Configure<S3Settings>(configuration.GetSection("AWS"));
        
        services.AddHttpContextAccessor();

        // In-memory counters behind the sign-in and registration limits (one per instance).
        services.AddSingleton<AttemptLimiter>();
        services.AddSingleton<AccountThrottle>();

        // E-mailed account links: verification, activation, password recovery.
        services.AddSingleton<AccountLinkSettings>();
        services.AddSingleton<AccountMailer>();
        services.AddScoped<AccountTokenService>();
        services.AddScoped<AccountLinkService>();

        services.AddScoped<IUserService, UserServices>();
        services.AddScoped<ITrainerService, TrainerServices>();
        services.AddScoped<IStudentService, StudentServices>();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<ProblemAccessService>();
        services.AddScoped<ContestAccessService>();
        services.AddScoped<SystemSettingsService>();
        services.AddScoped<IProblemServices, ProblemService>();
        services.AddScoped<IProblemDiscussionService, ProblemDiscussionService>();
        services.AddScoped<IContestService, ContestService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IGroupService, GroupService>();
        
        services.AddScoped<IAuthorizationHandler, StudentOwnerHandler>();
        services.AddScoped<IAuthorizationHandler, TrainerOwnerHandler>();
        services.AddScoped<IAuthorizationHandler, GroupMemberHandler>();
        services.AddScoped<IAuthorizationHandler, ContestOwnerHandler>();
        
        
        services.AddScoped<IEmailService, EmailService>();
        services.AddScoped<IS3Service, S3Service>();
        services.AddScoped<StudentAcceptedEmailHandler>();
        return services;
    }
}