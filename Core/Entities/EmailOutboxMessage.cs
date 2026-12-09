namespace MIO.Core.Entities;

/// <summary>
/// One transactional e-mail waiting to be delivered, or the record of how it ended. Written in
/// the same transaction as the change it reports, delivered by the outbox dispatcher, so a
/// restart or a provider outage never loses it.
///
/// No link token and no rendered content is stored. A message with a link refers to its
/// <see cref="UserToken"/> row; the token is created only at delivery time (and the row's hash
/// replaced), so nothing in this table can be used to sign in or change an account. Template
/// parameters (first name, user name, a requested address) are cleared once the message ends.
/// </summary>
public class EmailOutboxMessage
{
    public long Id { get; set; }

    /// <summary>One of <see cref="EmailOutboxKind"/>; selects the template.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>One of <see cref="EmailOutboxState"/>.</summary>
    public string State { get; set; } = EmailOutboxState.Pending;

    /// <summary>Fixed when the message is written; checked against the account again before delivery.</summary>
    public string Recipient { get; set; } = string.Empty;

    public int? UserId { get; set; }

    /// <summary>The link's token row (messages with a link only). No foreign key: it may be cleaned up.</summary>
    public int? UserTokenId { get; set; }

    /// <summary>Small JSON object of non-secret template values; null once the message has ended.</summary>
    public string? Parameters { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Not delivered after this moment (the link's expiry, or the maximum age).</summary>
    public DateTime ExpiresAt { get; set; }

    public DateTime NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? LastAttemptAt { get; set; }

    /// <summary>Set while one dispatcher owns the message; an expired lease means it was interrupted.</summary>
    public Guid? LeaseId { get; set; }
    public DateTime? LeaseUntil { get; set; }

    /// <summary>The provider of the latest attempt.</summary>
    public string? Provider { get; set; }

    /// <summary>
    /// Set after an attempt whose result is unknown (or that was interrupted): further attempts
    /// use the same provider only, so switching to the fallback can never add a second copy.
    /// </summary>
    public bool ProviderPinned { get; set; }

    public string? ProviderMessageId { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    /// <summary>Sanitized reason of the latest failure: a category and a status code, never content.</summary>
    public string? LastError { get; set; }
}

public static class EmailOutboxState
{
    public const string Pending = "Pending";
    public const string Processing = "Processing";
    public const string RetryScheduled = "RetryScheduled";
    public const string Sent = "Sent";

    /// <summary>Refused for good, or out of attempts.</summary>
    public const string Failed = "Failed";

    /// <summary>Its link (or the maximum age) ran out before it could be delivered.</summary>
    public const string Expired = "Expired";

    /// <summary>No longer true or safe to send: the link was used or replaced, the account or its address changed.</summary>
    public const string Superseded = "Superseded";

    /// <summary>Outside Production, the recipient is not on the allow list: never sent.</summary>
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
