namespace MIO.Core.Interfaces
{
    /// <summary>
    /// Delivers one message now through the configured provider. Business code does not call
    /// this directly: it writes to the e-mail outbox, and the outbox dispatcher delivers.
    /// </summary>
    public interface IEmailService
    {
        /// <summary>One delivery attempt; true only when the provider accepted the message.</summary>
        Task<bool> SendEmailAsync(string toEmail, string subject, string body);
        string AcceptedInMIOSubject();
        string AcceptedInMIOBody(string StudentName);

        /// <summary>The providers to try, in order (empty when none is configured).</summary>
        IReadOnlyList<string> Providers => ["default"];

        /// <summary>One attempt through one named provider, with the outcome classified.</summary>
        async Task<EmailDeliveryResult> DeliverAsync(OutgoingEmail message, string provider, CancellationToken cancellationToken)
            => await SendEmailAsync(message.To, message.Subject, message.Html)
                ? EmailDeliveryResult.Delivered(provider, null)
                : EmailDeliveryResult.NotSent(provider, "send-failed");
    }

    /// <summary>A rendered message. <see cref="Text"/> is the plain-text alternative.</summary>
    public sealed record OutgoingEmail(string To, string Subject, string Html, string? Text = null, string Kind = "general");

    public enum EmailDeliveryOutcome
    {
        /// <summary>The provider accepted the message.</summary>
        Sent,

        /// <summary>Certainly not sent (could not connect, refused before accepting, rate limit). Safe to try another provider.</summary>
        NotSent,

        /// <summary>Unknown whether it was sent (timeout or failure after the message was handed over). Never retried elsewhere.</summary>
        Ambiguous,

        /// <summary>Refused for good (invalid recipient or content). Not retried.</summary>
        Rejected,
    }

    /// <param name="Detail">Short sanitized reason (category and status code); never content, addresses or secrets.</param>
    /// <param name="RetryAfter">How long the provider asked us to wait, if it said.</param>
    public sealed record EmailDeliveryResult(
        EmailDeliveryOutcome Outcome, string Provider, string? ProviderMessageId, string? Detail, TimeSpan? RetryAfter = null)
    {
        public static EmailDeliveryResult Delivered(string provider, string? messageId) => new(EmailDeliveryOutcome.Sent, provider, messageId, null);
        public static EmailDeliveryResult NotSent(string provider, string detail, TimeSpan? retryAfter = null) => new(EmailDeliveryOutcome.NotSent, provider, null, detail, retryAfter);
        public static EmailDeliveryResult Ambiguous(string provider, string detail) => new(EmailDeliveryOutcome.Ambiguous, provider, null, detail);
        public static EmailDeliveryResult Rejected(string provider, string detail) => new(EmailDeliveryOutcome.Rejected, provider, null, detail);
    }
}
