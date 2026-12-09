using System.Text;
using MIO.Core.Settings;
using MIO.Infrastructure;

namespace MIO.API.Extensions;

/// <summary>
/// Fails start-up with a clear message when required configuration is missing or
/// unsafe, instead of failing later on the first request. Messages name settings,
/// never their values.
/// </summary>
public static class StartupConfigurationValidator
{
    public const int MinimumSigningKeyBytes = 32;

    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        var errors = new List<string>();

        var connectionString = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add("ConnectionStrings:DefaultConnection is not set.");
        }
        else if (LocalDatabaseGuard.RequiresLocalDatabase(environment.EnvironmentName) &&
                 !LocalDatabaseGuard.IsLocalServer(LocalDatabaseGuard.GetDataSource(connectionString)))
        {
            errors.Add(
                $"ConnectionStrings:DefaultConnection points at a non-local server, which is not allowed in the " +
                $"'{environment.EnvironmentName}' environment.");
        }

        var jwt = configuration.GetSection("Jwt").Get<JwtOptions>();
        if (jwt is null)
        {
            errors.Add("The 'Jwt' configuration section is missing.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(jwt.Issuer)) errors.Add("Jwt:Issuer is not set.");
            if (string.IsNullOrWhiteSpace(jwt.Audience)) errors.Add("Jwt:Audience is not set.");
            if (jwt.lifetime <= 0) errors.Add("Jwt:lifetime must be a positive number of minutes.");

            if (string.IsNullOrEmpty(jwt.signingkey))
                errors.Add("Jwt:signingkey is not set.");
            else if (Encoding.UTF8.GetByteCount(jwt.signingkey) < MinimumSigningKeyBytes)
                errors.Add($"Jwt:signingkey must be at least {MinimumSigningKeyBytes} bytes long.");
        }

        errors.AddRange(MIO.Infrastructure.Services.AccountLinkSettings.Problems(configuration, environment));

        // Writing e-mails to a folder instead of sending them is for local testing only.
        if (!string.IsNullOrWhiteSpace(configuration["Email:PickupDirectory"]) &&
            !LocalDatabaseGuard.RequiresLocalDatabase(environment.EnvironmentName))
        {
            errors.Add($"Email:PickupDirectory is allowed only in local test environments, not in '{environment.EnvironmentName}'.");
        }
        else
        {
            errors.AddRange(MIO.Infrastructure.Services.EmailConfiguration.Problems(configuration, environment));
        }
        errors.AddRange(MIO.Infrastructure.Services.EmailConfiguration.CorsProblems(configuration, environment));

        // Phase 5 media settings (OD-68, OD-70, OD-71). With Provider=S3 the AWS settings must
        // be real and the owner must have confirmed the private prefix policy.
        var aws = configuration.GetSection("AWS").Get<S3Settings>() ?? new S3Settings();
        var awsConfigured = !string.IsNullOrWhiteSpace(aws.AccessKey) && !string.IsNullOrWhiteSpace(aws.SecretKey) &&
                            !string.IsNullOrWhiteSpace(aws.BucketName) && !string.IsNullOrWhiteSpace(aws.Region) &&
                            !aws.AccessKey.StartsWith("dummy", StringComparison.OrdinalIgnoreCase) &&
                            !aws.SecretKey.StartsWith("dummy", StringComparison.OrdinalIgnoreCase);
        errors.AddRange(MIO.Infrastructure.Media.MediaOptions.From(configuration).Validate(awsConfigured));

        if (errors.Count > 0)
            throw new InvalidOperationException(
                "Invalid application configuration: " + string.Join(" ", errors) +
                " Provide these values through user-secrets (development) or environment variables (deployment).");
    }
}
