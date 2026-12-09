using Microsoft.AspNetCore.Authorization;
using MIO.Core.Settings;
using MIO.Core.Interfaces;
using MIO.Infrastructure.Services;
using MIO.API.Authorization;
using MIO.API.Authorization.Contest;
using MIO.Infrastructure.Events;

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
        services.AddScoped<AccountTokenService>();

        // Durable e-mail outbox: messages are written with the change they report and delivered
        // in the background (Brevo API, SMTP, or a pickup folder locally), surviving restarts.
        services.AddSingleton<EmailOutboxSignal>();
        services.AddScoped<EmailOutbox>();
        services.AddScoped<EmailOutboxProcessor>();
        services.AddHostedService<EmailOutboxDispatcher>();
        services.AddHttpClient(EmailService.BrevoHttpClient);
        services.AddScoped<AccountLinkService>();

        services.AddScoped<IUserService, UserServices>();
        services.AddScoped<ITrainerService, TrainerServices>();
        services.AddScoped<IStudentService, StudentServices>();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<ProblemAccessService>();
        services.AddScoped<ContestAccessService>();
        services.AddScoped<StudentStatistics>();
        services.AddScoped<SystemSettingsService>();
        services.AddScoped<IProblemServices, ProblemService>();
        services.AddScoped<IProblemDiscussionService, ProblemDiscussionService>();
        services.AddScoped<IContestService, ContestService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IGroupService, GroupService>();
        
        services.AddScoped<IAuthorizationHandler, GroupMemberHandler>();
        services.AddScoped<IAuthorizationHandler, ContestOwnerHandler>();
        
        
        services.AddScoped<IEmailService, EmailService>();
        services.AddScoped<IS3Service, S3Service>();

        // Phase 5 media: one storage provider chosen by Media:Provider, no fallback.
        // The options are validated at start-up (StartupConfigurationValidator).
        services.AddSingleton(sp => MIO.Infrastructure.Media.MediaOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<MIO.Infrastructure.Media.MediaLinkSigner>();
        services.AddScoped<MIO.Infrastructure.Media.IMediaStorage>(sp =>
            sp.GetRequiredService<MIO.Infrastructure.Media.MediaOptions>().Provider == MIO.Core.Entities.MediaProvider.S3
                ? new MIO.Infrastructure.Media.S3MediaStorage(sp.GetRequiredService<IS3Service>(), sp.GetRequiredService<MIO.Infrastructure.Media.MediaOptions>())
                : ActivatorUtilities.CreateInstance<MIO.Infrastructure.Media.LocalMediaStorage>(sp));
        services.AddScoped<MIO.Infrastructure.Media.MediaService>();
        // AWS-D6: fail closed; deliberately not configurable (see the policy's documentation).
        services.AddSingleton<MIO.Infrastructure.Media.IDirectUploadPolicy, MIO.Infrastructure.Media.PresignedPutDirectUploadPolicy>();
        services.AddScoped<MIO.Infrastructure.Media.MediaReportService>();
        services.AddScoped<MIO.API.Media.MediaLinkResultFilter>();
        // BUG-01: the gallery service was never registered, so every gallery request failed.
        services.AddScoped<IGalleryService, GalleryServices>();
        services.AddScoped<StudentAcceptedEmailHandler>();
        return services;
    }
}