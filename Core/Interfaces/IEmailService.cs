namespace MIO.Core.Interfaces
{
    public interface IEmailService
    {
        Task<bool> SendEmailAsync(string toEmail, string subject, string body);
        string AcceptedInMIOSubject();
        string AcceptedInMIOBody(string StudentName);

        IReadOnlyList<string> Providers => ["default"];

        async Task<EmailDeliveryResult> DeliverAsync(OutgoingEmail message, string provider, CancellationToken cancellationToken)
            => await SendEmailAsync(message.To, message.Subject, message.Html)
                ? EmailDeliveryResult.Delivered(provider, null)
                : EmailDeliveryResult.NotSent(provider, "send-failed");
    }

    public sealed record OutgoingEmail(string To, string Subject, string Html, string? Text = null, string Kind = "general");

    public enum EmailDeliveryOutcome
    {
        Sent,

        NotSent,

        Ambiguous,

        Rejected,
    }

    public sealed record EmailDeliveryResult(
        EmailDeliveryOutcome Outcome, string Provider, string? ProviderMessageId, string? Detail, TimeSpan? RetryAfter = null)
    {
        public static EmailDeliveryResult Delivered(string provider, string? messageId) => new(EmailDeliveryOutcome.Sent, provider, messageId, null);
        public static EmailDeliveryResult NotSent(string provider, string detail, TimeSpan? retryAfter = null) => new(EmailDeliveryOutcome.NotSent, provider, null, detail, retryAfter);
        public static EmailDeliveryResult Ambiguous(string provider, string detail) => new(EmailDeliveryOutcome.Ambiguous, provider, null, detail);
        public static EmailDeliveryResult Rejected(string provider, string detail) => new(EmailDeliveryOutcome.Rejected, provider, null, detail);
    }
}
