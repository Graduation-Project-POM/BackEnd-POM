using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MIO.Core.Interfaces;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services
{
    /// <summary>
    /// One delivery attempt through one provider: Brevo's HTTPS API, SMTP (STARTTLS on 587 or
    /// TLS on 465, never unencrypted), or a pickup folder for local tests. Every outcome is
    /// classified (sent / certainly not sent / unknown / refused) so the outbox can decide what is
    /// safe to do next. Nothing logged here contains an address, a link, the content or a secret.
    /// </summary>
    public class EmailService : IEmailService
    {
        public const string BrevoHttpClient = "brevo";

        private readonly ILogger<EmailService> _logger;
        private readonly EmailSettings _settings;
        private readonly IHttpClientFactory? _httpClients;

        public EmailService(ILogger<EmailService> logger, EmailSettings emailSettings)
            : this(logger, emailSettings, null) { }

        public EmailService(ILogger<EmailService> logger, EmailSettings emailSettings, IHttpClientFactory? httpClients)
        {
            _logger = logger;
            _settings = emailSettings;
            _httpClients = httpClients;
        }

        public IReadOnlyList<string> Providers => _settings.ProviderChain;

        public async Task<bool> SendEmailAsync(string toEmail, string subject, string body)
        {
            foreach (var provider in Providers)
            {
                var result = await DeliverAsync(new OutgoingEmail(toEmail, subject, body), provider, CancellationToken.None);
                if (result.Outcome == EmailDeliveryOutcome.Sent) return true;
                if (result.Outcome != EmailDeliveryOutcome.NotSent) return false;
            }
            return false;
        }

        public async Task<EmailDeliveryResult> DeliverAsync(OutgoingEmail message, string provider, CancellationToken cancellationToken)
        {
            // A recipient that does not parse (e.g. one carrying line breaks) is refused before any connection.
            if (!MailboxAddress.TryParse(message.To, out var recipient) || recipient.Address.Contains('\r') || recipient.Address.Contains('\n'))
                return EmailDeliveryResult.Rejected(provider, "invalid-recipient");
            if (string.IsNullOrWhiteSpace(_settings.SenderEmail) && provider != EmailSettings.ProviderPickup)
                return EmailDeliveryResult.NotSent(provider, "sender-not-configured");

            try
            {
                return provider switch
                {
                    EmailSettings.ProviderPickup => await PickupAsync(message, recipient),
                    EmailSettings.ProviderSmtp => await SmtpAsync(message, recipient, cancellationToken),
                    EmailSettings.ProviderBrevo => await BrevoAsync(message, cancellationToken),
                    _ => EmailDeliveryResult.NotSent(provider, "provider-not-configured"),
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError("E-mail delivery through {Provider} failed unexpectedly ({Error}).", provider, ex.GetType().Name);
                return EmailDeliveryResult.Ambiguous(provider, "unexpected:" + ex.GetType().Name);
            }
        }

        // Bilingual like every account e-mail (AccountEmails.Accepted).
        public string AcceptedInMIOSubject() => AccountEmails.Accepted(string.Empty).Subject;

        public string AcceptedInMIOBody(string StudentName) => AccountEmails.Accepted(StudentName).Body;

        // ── MIME (pickup and SMTP) ──────────────────────────────────────────────

        private MimeMessage BuildMime(OutgoingEmail message, MailboxAddress recipient)
        {
            var mime = new MimeMessage();
            mime.From.Add(new MailboxAddress(SenderName, _settings.SenderEmail));
            if (MailboxAddress.TryParse(_settings.ReplyTo, out var replyTo)) mime.ReplyTo.Add(replyTo);
            mime.To.Add(recipient);
            mime.Subject = message.Subject;
            // Automatic, transactional: auto-responders should not answer it.
            mime.Headers.Add("Auto-Submitted", "auto-generated");
            mime.Body = new BodyBuilder { HtmlBody = message.Html, TextBody = message.Text }.ToMessageBody();
            return mime;
        }

        private string SenderName => string.IsNullOrWhiteSpace(_settings.SenderName) ? "PMO" : _settings.SenderName;

        private async Task<EmailDeliveryResult> PickupAsync(OutgoingEmail message, MailboxAddress recipient)
        {
            if (string.IsNullOrWhiteSpace(_settings.PickupDirectory))
                return EmailDeliveryResult.NotSent(EmailSettings.ProviderPickup, "pickup-not-configured");
            var mime = BuildMime(message, recipient);
            Directory.CreateDirectory(_settings.PickupDirectory);
            var path = Path.Combine(_settings.PickupDirectory, $"{DateTime.UtcNow:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}.eml");
            await mime.WriteToAsync(path);
            return EmailDeliveryResult.Delivered(EmailSettings.ProviderPickup, mime.MessageId);
        }

        // ── SMTP ─────────────────────────────────────────────────────────────────

        private async Task<EmailDeliveryResult> SmtpAsync(OutgoingEmail message, MailboxAddress recipient, CancellationToken cancellationToken)
        {
            const string p = EmailSettings.ProviderSmtp;
            var host = _settings.EffectiveSmtpHost;
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrEmpty(_settings.EffectiveSmtpPassword))
                return EmailDeliveryResult.NotSent(p, "smtp-not-configured");

            var mime = BuildMime(message, recipient);
            var security = string.Equals(_settings.Smtp.Security, "SslOnConnect", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(_settings.Smtp.Host)
                ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.StartTls;   // the encryption is required, never optional

            using var smtp = new SmtpClient { Timeout = Math.Max(5, _settings.Smtp.TimeoutSeconds) * 1000 };
            try
            {
                await smtp.ConnectAsync(host, _settings.EffectiveSmtpPort, security, cancellationToken);
                await smtp.AuthenticateAsync(_settings.EffectiveSmtpUserName, _settings.EffectiveSmtpPassword, cancellationToken);
            }
            catch (AuthenticationException)
            {
                return EmailDeliveryResult.NotSent(p, "smtp-authentication-failed");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Nothing was handed over before the session was established.
                return EmailDeliveryResult.NotSent(p, "smtp-connect:" + ex.GetType().Name);
            }

            try
            {
                var response = await smtp.SendAsync(mime, cancellationToken);
                try { await smtp.DisconnectAsync(true, CancellationToken.None); } catch { /* already accepted */ }
                return EmailDeliveryResult.Delivered(p, Trim(response, 200));
            }
            catch (SmtpCommandException ex) when (ex.ErrorCode is SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.SenderNotAccepted or SmtpErrorCode.MessageNotAccepted)
            {
                var code = (int)ex.StatusCode;
                // The server answered with a refusal: certainly not delivered. 5xx is final, 4xx temporary.
                return code >= 500
                    ? EmailDeliveryResult.Rejected(p, $"smtp-{ex.ErrorCode}-{code}")
                    : EmailDeliveryResult.NotSent(p, $"smtp-{ex.ErrorCode}-{code}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The message may have reached the server: unknown.
                return EmailDeliveryResult.Ambiguous(p, "smtp-send:" + ex.GetType().Name);
            }
        }

        // ── Brevo HTTPS API ──────────────────────────────────────────────────────

        private static readonly HttpClient SharedClient = new();

        private async Task<EmailDeliveryResult> BrevoAsync(OutgoingEmail message, CancellationToken cancellationToken)
        {
            const string p = EmailSettings.ProviderBrevo;
            var brevo = _settings.Brevo;
            if (string.IsNullOrWhiteSpace(brevo.ApiKey))
                return EmailDeliveryResult.NotSent(p, "brevo-not-configured");
            if (!Uri.TryCreate((brevo.BaseUrl ?? "").TrimEnd('/') + "/v3/smtp/email", UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
                return EmailDeliveryResult.NotSent(p, "brevo-base-url-invalid");

            var payload = new Dictionary<string, object?>
            {
                ["sender"] = new { name = SenderName, email = _settings.SenderEmail },
                ["to"] = new[] { new { email = message.To } },
                ["subject"] = message.Subject,
                ["htmlContent"] = message.Html,
                ["headers"] = new Dictionary<string, string> { ["Auto-Submitted"] = "auto-generated" },
                ["tags"] = new[] { message.Kind },
            };
            if (!string.IsNullOrEmpty(message.Text)) payload["textContent"] = message.Text;
            if (MailboxAddress.TryParse(_settings.ReplyTo, out var replyTo)) payload["replyTo"] = new { email = replyTo.Address };

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(payload) };
            request.Headers.Add("api-key", brevo.ApiKey);
            request.Headers.Accept.ParseAdd("application/json");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, brevo.TimeoutSeconds)));
            var client = _httpClients?.CreateClient(BrevoHttpClient) ?? SharedClient;

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, timeout.Token);
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError)
            {
                return EmailDeliveryResult.NotSent(p, "brevo-connect:" + ex.HttpRequestError);
            }
            catch (HttpRequestException ex)
            {
                return EmailDeliveryResult.Ambiguous(p, "brevo-transport:" + ex.HttpRequestError);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return EmailDeliveryResult.Ambiguous(p, "brevo-timeout");
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                    return EmailDeliveryResult.Delivered(p, await MessageIdAsync(response));

                var retryAfter = RetryAfterOf(response);
                return status switch
                {
                    // Refused before anything was queued: certainly not sent.
                    401 => EmailDeliveryResult.NotSent(p, "brevo-401-unauthorized", TimeSpan.FromMinutes(15)),
                    402 => EmailDeliveryResult.NotSent(p, "brevo-402-quota", retryAfter ?? TimeSpan.FromHours(1)),
                    403 => EmailDeliveryResult.NotSent(p, "brevo-403-forbidden", TimeSpan.FromMinutes(15)),
                    429 => EmailDeliveryResult.NotSent(p, "brevo-429-rate-limited", retryAfter ?? TimeSpan.FromMinutes(1)),
                    400 or 404 or 413 or 422 => EmailDeliveryResult.Rejected(p, $"brevo-{status}"),
                    // A server error may or may not have queued the message.
                    _ => EmailDeliveryResult.Ambiguous(p, $"brevo-{status}"),
                };
            }
        }

        private static async Task<string?> MessageIdAsync(HttpResponseMessage response)
        {
            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return doc.RootElement.TryGetProperty("messageId", out var id) ? Trim(id.GetString(), 200) : null;
            }
            catch (JsonException) { return null; }
        }

        private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
        {
            if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
            if (response.Headers.RetryAfter?.Date is { } date) return date - DateTimeOffset.UtcNow;
            if (response.Headers.TryGetValues("x-sib-ratelimit-reset", out var values) &&
                int.TryParse(values.FirstOrDefault(), out var seconds) && seconds > 0)
                return TimeSpan.FromSeconds(seconds);
            return null;
        }

        private static string? Trim(string? value, int max) =>
            value == null ? null : value.Length <= max ? value : value[..max];
    }
}
