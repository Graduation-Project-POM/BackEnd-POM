using System.Net.Mail;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>
/// Start-up checks of the e-mail settings. A wrong or incomplete configuration stops start-up
/// (named by key, never by value). A provider that is merely unreachable does not: messages stay
/// in the outbox and are retried, and the rest of the platform keeps working.
/// </summary>
public static class EmailConfiguration
{
    public static IEnumerable<string> Problems(IConfiguration configuration, IHostEnvironment environment)
    {
        var settings = configuration.GetSection("Email").Get<EmailSettings>() ?? new EmailSettings();
        var local = LocalDatabaseGuard.RequiresLocalDatabase(environment.EnvironmentName);
        var production = environment.IsProduction();
        var provider = settings.EffectiveProvider;

        if (provider is not (EmailSettings.ProviderBrevo or EmailSettings.ProviderSmtp or EmailSettings.ProviderPickup or EmailSettings.ProviderNone))
        {
            yield return "Email:Provider must be Brevo, Smtp or Pickup.";
            yield break;
        }

        if (!local)
        {
            if (provider == EmailSettings.ProviderNone)
                yield return "Email:Provider is not set (Brevo or Smtp); without it no account e-mail can be delivered.";
            if (provider == EmailSettings.ProviderPickup)
                yield return "Email:Provider 'Pickup' is for local testing only.";
        }

        var fallback = settings.EffectiveFallback;
        if (fallback.Length > 0 && fallback != EmailSettings.ProviderSmtp)
            yield return "Email:Fallback can only be Smtp (or empty).";
        else if (fallback == provider)
            yield return "Email:Fallback must differ from Email:Provider.";

        if (!settings.UsesRealProvider) yield break;

        if (string.IsNullOrWhiteSpace(settings.SenderEmail) || !MailAddress.TryCreate(settings.SenderEmail, out _))
            yield return "Email:SenderEmail must be a valid address (the verified sender).";
        if (!string.IsNullOrWhiteSpace(settings.ReplyTo) && !MailAddress.TryCreate(settings.ReplyTo, out _))
            yield return "Email:ReplyTo must be a valid address.";

        if (provider == EmailSettings.ProviderBrevo)
        {
            if (string.IsNullOrWhiteSpace(settings.Brevo.ApiKey))
                yield return "Email:Brevo:ApiKey is not set (environment variable Email__Brevo__ApiKey).";
            if (!Uri.TryCreate(settings.Brevo.BaseUrl, UriKind.Absolute, out var brevo) || brevo.Scheme != Uri.UriSchemeHttps)
                yield return "Email:Brevo:BaseUrl must be an https address.";
            if (settings.Brevo.TimeoutSeconds is < 5 or > 120)
                yield return "Email:Brevo:TimeoutSeconds must be between 5 and 120.";
        }

        if (provider == EmailSettings.ProviderSmtp || fallback == EmailSettings.ProviderSmtp)
        {
            if (string.IsNullOrWhiteSpace(settings.EffectiveSmtpHost))
                yield return "Email:Smtp:Host is not set.";
            if (string.IsNullOrEmpty(settings.EffectiveSmtpPassword))
                yield return "Email:Smtp:Password is not set (environment variable Email__Smtp__Password).";
            if (settings.EffectiveSmtpPort is < 1 or > 65535)
                yield return "Email:Smtp:Port must be a valid port (587 with StartTls, 465 with SslOnConnect).";
            if (!string.Equals(settings.Smtp.Security, "StartTls", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(settings.Smtp.Security, "SslOnConnect", StringComparison.OrdinalIgnoreCase))
                yield return "Email:Smtp:Security must be StartTls or SslOnConnect (unencrypted SMTP is not supported).";
            if (settings.Smtp.TimeoutSeconds is < 5 or > 120)
                yield return "Email:Smtp:TimeoutSeconds must be between 5 and 120.";
        }

        // Development, testing and staging never write to real people by accident.
        if (!production && (settings.AllowedRecipients ?? []).All(string.IsNullOrWhiteSpace))
            yield return $"Email:AllowedRecipients must list the test recipients when a real e-mail provider is used outside Production ('{environment.EnvironmentName}').";

        var outbox = settings.Outbox;
        if (outbox.MaxAttempts < 1 || outbox.BatchSize < 1 || outbox.PollSeconds < 1 || outbox.LeaseSeconds < 30 ||
            outbox.FirstRetrySeconds < 1 || outbox.MaxRetrySeconds < outbox.FirstRetrySeconds || outbox.MaxAgeHours < 1 ||
            outbox.RetentionDays < 1 || outbox.MinimumRemainingMinutes < 1)
            yield return "Email:Outbox settings must be positive (LeaseSeconds at least 30, MaxRetrySeconds at least FirstRetrySeconds).";

        // The lease is renewed before every provider attempt; one attempt must end well inside it,
        // or another instance could take the message over while it is still being sent.
        var longestAttempt = Math.Max(settings.Brevo.TimeoutSeconds, settings.Smtp.TimeoutSeconds);
        if (outbox.LeaseSeconds < longestAttempt + 30)
            yield return $"Email:Outbox:LeaseSeconds must be at least the longest provider timeout plus 30 seconds ({longestAttempt + 30}).";
    }

    /// <summary>Outside local development the browser origins allowed to call the API must be listed, https only.</summary>
    public static IEnumerable<string> CorsProblems(IConfiguration configuration, IHostEnvironment environment)
    {
        if (LocalDatabaseGuard.RequiresLocalDatabase(environment.EnvironmentName)) yield break;
        var origins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        if (origins.Length == 0)
        {
            yield return "Cors:AllowedOrigins is not set (the address of the website that calls this API).";
            yield break;
        }
        foreach (var origin in origins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query))
            {
                yield return "Cors:AllowedOrigins entries must be https origins such as https://example.org (no path).";
                yield break;
            }
        }

        // The website the e-mailed links open must itself be allowed to call the API.
        if (Uri.TryCreate(configuration["Frontend:BaseUrl"], UriKind.Absolute, out var frontend) &&
            !origins.Any(o => Uri.TryCreate(o, UriKind.Absolute, out var allowed) &&
                              Uri.Compare(allowed, frontend, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0))
            yield return "Cors:AllowedOrigins must include the origin of Frontend:BaseUrl.";
    }
}
