namespace MIO.Core.Settings
{
    public class EmailSettings
    {
        public const string ProviderBrevo = "Brevo";
        public const string ProviderSmtp = "Smtp";
        public const string ProviderPickup = "Pickup";
        public const string ProviderNone = "None";

        public string Provider { get; set; } = string.Empty;

        public string Fallback { get; set; } = string.Empty;

        public string SenderEmail { get; set; } = string.Empty;
        public string SenderName { get; set; } = string.Empty;

        public string ReplyTo { get; set; } = string.Empty;

        public string SenderPassword { get; set; } = string.Empty;
        public string SmtpHost { get; set; } = string.Empty;
        public int Port { get; set; }

        public string PickupDirectory { get; set; } = string.Empty;

        public BrevoSettings Brevo { get; set; } = new();
        public SmtpSettings Smtp { get; set; } = new();
        public EmailOutboxSettings Outbox { get; set; } = new();

        public string[] AllowedRecipients { get; set; } = [];

        public string EffectiveProvider
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Provider))
                {
                    foreach (var known in new[] { ProviderBrevo, ProviderSmtp, ProviderPickup, ProviderNone })
                        if (string.Equals(Provider.Trim(), known, StringComparison.OrdinalIgnoreCase)) return known;
                    return Provider.Trim();
                }
                if (!string.IsNullOrWhiteSpace(PickupDirectory)) return ProviderPickup;
                if (!string.IsNullOrWhiteSpace(EffectiveSmtpHost) && !string.IsNullOrEmpty(EffectiveSmtpPassword)) return ProviderSmtp;
                return ProviderNone;
            }
        }

        public string EffectiveFallback =>
            string.Equals(Fallback?.Trim(), ProviderSmtp, StringComparison.OrdinalIgnoreCase) ? ProviderSmtp
            : string.IsNullOrWhiteSpace(Fallback) ? string.Empty : Fallback.Trim();

        public string EffectiveSmtpHost => !string.IsNullOrWhiteSpace(Smtp.Host) ? Smtp.Host.Trim() : SmtpHost?.Trim() ?? string.Empty;
        public int EffectiveSmtpPort => !string.IsNullOrWhiteSpace(Smtp.Host) ? Smtp.Port : Port > 0 ? Port : 587;
        public string EffectiveSmtpUserName => !string.IsNullOrWhiteSpace(Smtp.UserName) ? Smtp.UserName.Trim() : SenderEmail;
        public string EffectiveSmtpPassword => !string.IsNullOrEmpty(Smtp.Password) ? Smtp.Password : SenderPassword;

        public IReadOnlyList<string> ProviderChain
        {
            get
            {
                var primary = EffectiveProvider;
                if (primary == ProviderNone) return [];
                var fallback = EffectiveFallback;
                return fallback.Length > 0 && fallback != primary && primary != ProviderPickup ? [primary, fallback] : [primary];
            }
        }

        public bool UsesRealProvider => ProviderChain.Any(p => p is ProviderBrevo or ProviderSmtp);

        public bool IsRecipientAllowed(string address)
        {
            foreach (var entry in AllowedRecipients ?? [])
            {
                var rule = entry?.Trim() ?? string.Empty;
                if (rule.Length == 0) continue;
                if (rule.StartsWith('@')
                        ? address.EndsWith(rule, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(address, rule, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }

    public class BrevoSettings
    {
        public string ApiKey { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = "https://api.brevo.com";
        public int TimeoutSeconds { get; set; } = 20;
    }

    public class SmtpSettings
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 587;

        public string Security { get; set; } = "StartTls";

        public string UserName { get; set; } = string.Empty;

        public string Password { get; set; } = string.Empty;
        public int TimeoutSeconds { get; set; } = 30;
    }

    public class EmailOutboxSettings
    {
        public int PollSeconds { get; set; } = 15;
        public int BatchSize { get; set; } = 10;
        public int MaxAttempts { get; set; } = 8;

        public int LeaseSeconds { get; set; } = 120;
        public int FirstRetrySeconds { get; set; } = 30;
        public int MaxRetrySeconds { get; set; } = 3600;

        public int MaxAgeHours { get; set; } = 24;

        public int MinimumRemainingMinutes { get; set; } = 2;

        public int RetentionDays { get; set; } = 30;
    }
}
