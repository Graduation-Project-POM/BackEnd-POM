namespace MIO.Core.Settings
{
    /// <summary>
    /// The "Email" configuration section. Secrets (Brevo API key, SMTP password) come only from
    /// user-secrets locally or from environment variables on the host (Email__Brevo__ApiKey,
    /// Email__Smtp__Password); they are never committed. Changing a value needs a restart, no code.
    /// </summary>
    public class EmailSettings
    {
        public const string ProviderBrevo = "Brevo";
        public const string ProviderSmtp = "Smtp";
        public const string ProviderPickup = "Pickup";
        public const string ProviderNone = "None";

        /// <summary>
        /// Brevo (HTTPS API), Smtp, or Pickup (local testing: .eml files in <see cref="PickupDirectory"/>).
        /// Empty: inferred from the older settings (pickup folder, or SMTP host with a password), else none.
        /// </summary>
        public string Provider { get; set; } = string.Empty;

        /// <summary>Optional second provider ("Smtp") used only when the first one certainly did not send.</summary>
        public string Fallback { get; set; } = string.Empty;

        public string SenderEmail { get; set; } = string.Empty;
        public string SenderName { get; set; } = string.Empty;

        /// <summary>Optional Reply-To address (a mailbox somebody reads).</summary>
        public string ReplyTo { get; set; } = string.Empty;

        /// <summary>Older single-provider settings, still honoured for SMTP when Email:Smtp is not set.</summary>
        public string SenderPassword { get; set; } = string.Empty;
        public string SmtpHost { get; set; } = string.Empty;
        public int Port { get; set; }

        /// <summary>
        /// Local testing only (Development and Testing environments; start-up refuses it
        /// elsewhere): when set, messages are written to this folder as .eml files instead
        /// of being sent, so links can be followed without a mail server.
        /// </summary>
        public string PickupDirectory { get; set; } = string.Empty;

        public BrevoSettings Brevo { get; set; } = new();
        public SmtpSettings Smtp { get; set; } = new();
        public EmailOutboxSettings Outbox { get; set; } = new();

        /// <summary>
        /// Outside Production a real provider delivers only to these recipients (exact addresses,
        /// or "@domain" for a whole domain); everything else is suppressed, never sent. Production
        /// ignores this list.
        /// </summary>
        public string[] AllowedRecipients { get; set; } = [];

        public string EffectiveProvider
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Provider))
                {
                    foreach (var known in new[] { ProviderBrevo, ProviderSmtp, ProviderPickup, ProviderNone })
                        if (string.Equals(Provider.Trim(), known, StringComparison.OrdinalIgnoreCase)) return known;
                    return Provider.Trim();   // unknown: reported by the start-up validation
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

        /// <summary>The providers to try, in order.</summary>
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
        /// <summary>Secret. Environment variable Email__Brevo__ApiKey on the host.</summary>
        public string ApiKey { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = "https://api.brevo.com";
        public int TimeoutSeconds { get; set; } = 20;
    }

    public class SmtpSettings
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 587;

        /// <summary>StartTls (port 587) or SslOnConnect (port 465). Unencrypted SMTP is not supported.</summary>
        public string Security { get; set; } = "StartTls";

        /// <summary>The SMTP login (for Brevo this is not an e-mail address). Defaults to SenderEmail.</summary>
        public string UserName { get; set; } = string.Empty;

        /// <summary>Secret. Environment variable Email__Smtp__Password on the host.</summary>
        public string Password { get; set; } = string.Empty;
        public int TimeoutSeconds { get; set; } = 30;
    }

    public class EmailOutboxSettings
    {
        /// <summary>How often the outbox is checked when nothing signalled new work.</summary>
        public int PollSeconds { get; set; } = 15;
        public int BatchSize { get; set; } = 10;
        public int MaxAttempts { get; set; } = 8;

        /// <summary>A claimed message not finished within this time counts as interrupted.</summary>
        public int LeaseSeconds { get; set; } = 120;
        public int FirstRetrySeconds { get; set; } = 30;
        public int MaxRetrySeconds { get; set; } = 3600;

        /// <summary>Messages without a link are given up after this many hours.</summary>
        public int MaxAgeHours { get; set; } = 24;

        /// <summary>A link with less validity left than this is not sent any more (the user asks again).</summary>
        public int MinimumRemainingMinutes { get; set; } = 2;

        /// <summary>Finished messages (sent, failed, expired, superseded, suppressed) are deleted after this many days.</summary>
        public int RetentionDays { get; set; } = 30;
    }
}
