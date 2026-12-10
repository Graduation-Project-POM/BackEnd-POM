namespace MIO.Core.Entities;

public class EmailOutboxMessage
{
    public long Id { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string State { get; set; } = EmailOutboxState.Pending;

    public string Recipient { get; set; } = string.Empty;

    public int? UserId { get; set; }

    public int? UserTokenId { get; set; }

    public string? Parameters { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? LastAttemptAt { get; set; }

    public Guid? LeaseId { get; set; }
    public DateTime? LeaseUntil { get; set; }

    public string? Provider { get; set; }

    public bool ProviderPinned { get; set; }

    public string? ProviderMessageId { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    public string? LastError { get; set; }
}

public static class EmailOutboxState
{
    public const string Pending = "Pending";
    public const string Processing = "Processing";
    public const string RetryScheduled = "RetryScheduled";
    public const string Sent = "Sent";

    public const string Failed = "Failed";

    public const string Expired = "Expired";

    public const string Superseded = "Superseded";

    public const string Suppressed = "Suppressed";

    public static readonly string[] Finished = [Sent, Failed, Expired, Superseded, Suppressed];
}

public static class EmailOutboxKind
{
    public const string Verification = "verification";
    public const string Activation = "activation";
    public const string PasswordReset = "recovery";
    public const string EmailChange = "email-change";
    public const string EmailChangeNotice = "email-change-notice";
    public const string RegistrationAttempt = "registration-attempt";
    public const string Accepted = "accepted";

    public static bool HasLink(string kind) => kind is Verification or Activation or PasswordReset or EmailChange;
}
