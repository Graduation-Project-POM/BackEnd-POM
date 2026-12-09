using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MIO.Core.Entities;
using MIO.Core.Interfaces;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>Wakes the dispatcher when a message has been written, instead of waiting for the next poll.</summary>
public sealed class EmailOutboxSignal
{
    private TaskCompletionSource _pulse = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastSignal = long.MinValue / 2;

    public void Notify()
    {
        Interlocked.Exchange(ref _lastSignal, Environment.TickCount64);
        Interlocked.Exchange(ref _pulse, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    /// <summary>
    /// True for a few seconds after a signal. The writing transaction may commit a little after
    /// the signal (an outer transaction), so the dispatcher keeps looking for a short while.
    /// </summary>
    public bool RecentlySignalled(TimeSpan window) => Environment.TickCount64 - Interlocked.Read(ref _lastSignal) < window.TotalMilliseconds;

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try { await Volatile.Read(ref _pulse).Task.WaitAsync(timeout, cancellationToken); }
        catch (TimeoutException) { }
    }
}

/// <summary>
/// Writes messages to the outbox inside the caller's unit of work (call SaveChanges in the same
/// transaction as the change the message reports, then <see cref="EmailOutboxSignal.Notify"/>).
/// </summary>
public sealed class EmailOutbox(AppDbContext db, TimeProvider time, EmailSettings settings)
{
    public EmailOutboxMessage Add(string kind, string recipient, int? userId, int? userTokenId = null,
        DateTime? expiresAt = null, IReadOnlyDictionary<string, string>? parameters = null)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var message = new EmailOutboxMessage
        {
            Kind = kind,
            State = EmailOutboxState.Pending,
            Recipient = recipient,
            UserId = userId,
            UserTokenId = userTokenId,
            Parameters = parameters is { Count: > 0 } ? JsonSerializer.Serialize(parameters) : null,
            CreatedAt = now,
            NextAttemptAt = now,
            ExpiresAt = expiresAt ?? now.AddHours(Math.Max(1, settings.Outbox.MaxAgeHours)),
        };
        db.EmailOutbox.Add(message);
        return message;
    }

    /// <summary>
    /// The account's messages that have not been delivered yet are not sent any more (administrator
    /// recovery, address correction). Takes part in the caller's transaction.
    /// </summary>
    public static Task<int> SupersedePendingAsync(AppDbContext db, int userId, DateTime now) =>
        db.EmailOutbox
            .Where(m => m.UserId == userId &&
                        (m.State == EmailOutboxState.Pending || m.State == EmailOutboxState.RetryScheduled))
            .ExecuteUpdateAsync(u => u
                .SetProperty(m => m.State, EmailOutboxState.Superseded)
                .SetProperty(m => m.CompletedAt, (DateTime?)now)
                .SetProperty(m => m.Parameters, (string?)null)
                .SetProperty(m => m.LastError, "superseded-by-account-change"));
}

/// <summary>Counts for operators; contains no address, content or token.</summary>
public sealed record EmailOutboxSummary(
    IReadOnlyDictionary<string, int> ByState, double? OldestWaitingMinutes,
    IReadOnlyDictionary<string, int> RecentErrors, IReadOnlyList<string> Providers, string Environment);

/// <summary>
/// Delivers due outbox messages. Safe with several instances: a message is claimed with an
/// update that skips rows another instance holds (READPAST) and stamps a lease; every later
/// change requires that lease. A message whose lease ran out was interrupted (restart, crash)
/// and is claimed again — pinned to the provider it was being sent through.
///
/// Delivery is at least once with mitigations, not exactly once: a provider can accept a
/// message and the answer be lost. Such an attempt is "ambiguous"; it is retried only through
/// the same provider, and a message with a link gets a NEW token on every attempt, so if both
/// copies arrive only the newest link works.
/// </summary>
public sealed class EmailOutboxProcessor(
    AppDbContext db, IEmailService email, EmailSettings settings, AccountLinkSettings links,
    TimeProvider time, IHostEnvironment environment, ILogger<EmailOutboxProcessor> logger)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;
    private EmailOutboxSettings Options => settings.Outbox;

    /// <summary>Processes due messages until none is left (bounded). Returns how many were handled.</summary>
    public async Task<int> ProcessDueAsync(CancellationToken cancellationToken)
    {
        var handled = 0;
        for (var round = 0; round < 20 && !cancellationToken.IsCancellationRequested; round++)
        {
            var lease = Guid.NewGuid();
            var claimed = await ClaimAsync(lease, cancellationToken);
            if (claimed.Count == 0) break;
            foreach (var id in claimed)
            {
                await ProcessAsync(id, lease, cancellationToken);
                handled++;
            }
        }
        return handled;
    }

    private async Task<List<long>> ClaimAsync(Guid lease, CancellationToken cancellationToken)
    {
        var now = Now;
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            // Old values are read in SET, so an expired "Processing" row is recognised as interrupted.
            command.CommandText = @"
WITH due AS (
    SELECT TOP (@batch) * FROM [EmailOutbox] WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE ([State] IN ('Pending', 'RetryScheduled') AND [NextAttemptAt] <= @now)
       OR ([State] = 'Processing' AND [LeaseUntil] < @now)
    ORDER BY [NextAttemptAt], [Id])
UPDATE due SET
    [ProviderPinned] = CASE WHEN [State] = 'Processing' AND [Provider] IS NOT NULL THEN CAST(1 AS bit) ELSE [ProviderPinned] END,
    [LastError] = CASE WHEN [State] = 'Processing' THEN N'interrupted' ELSE [LastError] END,
    [State] = 'Processing', [LeaseId] = @lease, [LeaseUntil] = @leaseUntil,
    [Attempts] = [Attempts] + 1, [LastAttemptAt] = @now
OUTPUT inserted.[Id];";
            Add(command, "@batch", Math.Clamp(Options.BatchSize, 1, 100));
            Add(command, "@now", now);
            Add(command, "@lease", lease);
            Add(command, "@leaseUntil", LeaseEnd(now));

            var ids = new List<long>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetInt64(0));
            return ids;
        }
        finally
        {
            if (opened) await db.Database.CloseConnectionAsync();
        }
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private DateTime LeaseEnd(DateTime now) => now.AddSeconds(Math.Max(30, Options.LeaseSeconds));

    /// <summary>
    /// Extends this worker's lease. A batch is handled one message after another, so a message
    /// late in the batch would otherwise reach the end of the lease it got when it was claimed,
    /// and another instance could take it over while this one sends it. False when the message
    /// has already been taken over (its lease id changed): then this worker must not touch it.
    /// </summary>
    private Task<int> RenewLeaseAsync(long id, Guid lease, string? provider = null)
    {
        var until = LeaseEnd(Now);
        var row = db.EmailOutbox.Where(m => m.Id == id && m.LeaseId == lease && m.State == EmailOutboxState.Processing);
        return provider == null
            ? row.ExecuteUpdateAsync(u => u.SetProperty(m => m.LeaseUntil, (DateTime?)until), CancellationToken.None)
            : row.ExecuteUpdateAsync(u => u.SetProperty(m => m.LeaseUntil, (DateTime?)until).SetProperty(m => m.Provider, provider), CancellationToken.None);
    }

    private async Task ProcessAsync(long id, Guid lease, CancellationToken cancellationToken)
    {
        if (await RenewLeaseAsync(id, lease) == 0) return;   // taken over by another instance
        var message = await db.EmailOutbox.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.LeaseId == lease, cancellationToken);
        if (message == null) return;   // lease lost

        try
        {
            var now = Now;
            if (message.Attempts > Math.Max(1, Options.MaxAttempts))
            {
                await FinishAsync(message, lease, EmailOutboxState.Failed, "attempts-exhausted");
                return;
            }
            if (message.ExpiresAt <= now)
            {
                await FinishAsync(message, lease, EmailOutboxState.Expired, "expired-before-delivery");
                return;
            }
            if (!environment.IsProduction() && settings.UsesRealProvider && !settings.IsRecipientAllowed(message.Recipient))
            {
                await FinishAsync(message, lease, EmailOutboxState.Suppressed, "recipient-not-allowed-outside-production");
                return;
            }

            var (content, skip) = await RenderAsync(message, now);
            if (content == null)
            {
                await FinishAsync(message, lease, skip!.Value.State, skip.Value.Reason);
                return;
            }

            var providers = message.ProviderPinned && message.Provider != null ? new[] { message.Provider } : email.Providers.ToArray();
            if (providers.Length == 0)
            {
                await RetryAsync(message, lease, EmailDeliveryResult.NotSent("none", "provider-not-configured"), pinned: false);
                return;
            }

            EmailDeliveryResult? result = null;
            foreach (var provider in providers)
            {
                // Recorded before the attempt, with a fresh lease: if this process stops now, the next
                // claim knows which provider may already have the message and uses only that one.
                // If another instance has taken the message over, this one sends nothing.
                if (await RenewLeaseAsync(id, lease, provider) == 0)
                {
                    logger.LogWarning("Outbox e-mail {MessageId} was taken over by another instance before sending; not sent here.", id);
                    return;
                }

                try
                {
                    result = await email.DeliverAsync(content, provider, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;   // shutting down: the lease runs out and the message is retried (pinned)
                }
                catch (Exception ex)
                {
                    result = EmailDeliveryResult.Ambiguous(provider, "exception:" + ex.GetType().Name);
                }

                // Only a certain "not sent" allows the next provider; anything else stops here.
                if (result.Outcome != EmailDeliveryOutcome.NotSent) break;
            }

            switch (result!.Outcome)
            {
                case EmailDeliveryOutcome.Sent:
                    await db.EmailOutbox.Where(m => m.Id == id && m.LeaseId == lease).ExecuteUpdateAsync(u => u
                        .SetProperty(m => m.State, EmailOutboxState.Sent)
                        .SetProperty(m => m.SentAt, (DateTime?)Now)
                        .SetProperty(m => m.CompletedAt, (DateTime?)Now)
                        .SetProperty(m => m.Provider, result.Provider)
                        .SetProperty(m => m.ProviderMessageId, result.ProviderMessageId)
                        .SetProperty(m => m.Parameters, (string?)null)
                        .SetProperty(m => m.LastError, (string?)null)
                        .SetProperty(m => m.LeaseId, (Guid?)null)
                        .SetProperty(m => m.LeaseUntil, (DateTime?)null), CancellationToken.None);
                    logger.LogInformation("Outbox e-mail {MessageId} ({Kind}) sent through {Provider} after {Attempts} attempt(s).",
                        id, message.Kind, result.Provider, message.Attempts);
                    break;
                case EmailDeliveryOutcome.Rejected:
                    await FinishAsync(message, lease, EmailOutboxState.Failed, result.Detail ?? "rejected");
                    break;
                default:
                    await RetryAsync(message, lease, result, pinned: result.Outcome == EmailDeliveryOutcome.Ambiguous);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Database trouble while handling: leave the lease to expire; the message is retried.
            logger.LogError("Outbox e-mail {MessageId} could not be processed ({Error}).", id, ex.GetType().Name);
        }
    }

    private async Task RetryAsync(EmailOutboxMessage message, Guid lease, EmailDeliveryResult result, bool pinned)
    {
        var now = Now;
        if (message.Attempts >= Math.Max(1, Options.MaxAttempts))
        {
            await FinishAsync(message, lease, EmailOutboxState.Failed, Truncate("attempts-exhausted:" + result.Detail));
            return;
        }

        var first = Math.Max(1, Options.FirstRetrySeconds);
        var max = Math.Max(first, Options.MaxRetrySeconds);
        var backoff = Math.Min(max, first * Math.Pow(2, Math.Max(0, message.Attempts - 1)));
        backoff *= 0.8 + Random.Shared.NextDouble() * 0.4;   // jitter, so instances do not retry in step
        var delay = TimeSpan.FromSeconds(backoff);
        if (result.RetryAfter is { } asked && asked > delay)
            delay = asked > TimeSpan.FromHours(6) ? TimeSpan.FromHours(6) : asked;

        var next = now + delay;
        if (next >= message.ExpiresAt)
        {
            await FinishAsync(message, lease, EmailOutboxState.Expired, Truncate("expired-while-retrying:" + result.Detail));
            return;
        }

        await db.EmailOutbox.Where(m => m.Id == message.Id && m.LeaseId == lease).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.State, EmailOutboxState.RetryScheduled)
            .SetProperty(m => m.NextAttemptAt, next)
            .SetProperty(m => m.ProviderPinned, pinned)
            .SetProperty(m => m.Provider, result.Provider)
            .SetProperty(m => m.LastError, Truncate(result.Detail))
            .SetProperty(m => m.LeaseId, (Guid?)null)
            .SetProperty(m => m.LeaseUntil, (DateTime?)null), CancellationToken.None);

        logger.LogWarning("Outbox e-mail {MessageId} ({Kind}) not delivered through {Provider} ({Outcome}: {Detail}); attempt {Attempts}, retry in {Seconds:0} s{Pinned}.",
            message.Id, message.Kind, result.Provider, result.Outcome, result.Detail, message.Attempts, delay.TotalSeconds,
            pinned ? " (same provider only)" : "");
    }

    private async Task FinishAsync(EmailOutboxMessage message, Guid lease, string state, string? reason)
    {
        await db.EmailOutbox.Where(m => m.Id == message.Id && m.LeaseId == lease).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.State, state)
            .SetProperty(m => m.CompletedAt, (DateTime?)Now)
            .SetProperty(m => m.Parameters, (string?)null)
            .SetProperty(m => m.LastError, Truncate(reason))
            .SetProperty(m => m.LeaseId, (Guid?)null)
            .SetProperty(m => m.LeaseUntil, (DateTime?)null), CancellationToken.None);

        var level = state == EmailOutboxState.Failed ? LogLevel.Error : LogLevel.Information;
        logger.Log(level, "Outbox e-mail {MessageId} ({Kind}) ended as {State}: {Reason}.", message.Id, message.Kind, state, Truncate(reason));
    }

    private static string? Truncate(string? value) => value == null ? null : value.Length <= 200 ? value : value[..200];

    // ── Content, built at delivery time ──────────────────────────────────────

    private async Task<(OutgoingEmail? Content, (string State, string Reason)? Skip)> RenderAsync(EmailOutboxMessage message, DateTime now)
    {
        var parameters = message.Parameters == null
            ? new Dictionary<string, string>()
            : JsonSerializer.Deserialize<Dictionary<string, string>>(message.Parameters) ?? new();

        var user = message.UserId is { } userId
            ? await db.Users.AsNoTracking().Where(u => u.Id == userId)
                .Select(u => new { u.FirstName, u.UserName, u.Email, u.IsActive }).FirstOrDefaultAsync()
            : null;
        if (message.UserId != null && user == null)
            return (null, (EmailOutboxState.Superseded, "account-no-longer-exists"));

        var firstName = user?.FirstName ?? parameters.GetValueOrDefault("firstName") ?? string.Empty;
        bool SentToCurrentAddress() => user != null && string.Equals(user.Email, message.Recipient, StringComparison.OrdinalIgnoreCase);

        if (EmailOutboxKind.HasLink(message.Kind))
        {
            if (user == null || message.UserTokenId == null)
                return (null, (EmailOutboxState.Failed, "link-message-without-token"));

            var token = await db.UserTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == message.UserTokenId);
            if (token == null || token.UsedAt != null || token.RevokedAt != null)
                return (null, (EmailOutboxState.Superseded, "link-used-or-replaced"));
            if (!string.Equals(token.Email, message.Recipient, StringComparison.OrdinalIgnoreCase))
                return (null, (EmailOutboxState.Superseded, "recipient-differs-from-link"));

            var remaining = token.ExpiresAt - now;
            if (remaining < TimeSpan.FromMinutes(Math.Max(1, Options.MinimumRemainingMinutes)))
                return (null, (EmailOutboxState.Expired, "link-expired-before-delivery"));

            // Links for the account's own address go only to the address it has now: after an
            // address correction nothing more goes to the old one. A change confirmation goes to the new one.
            if (message.Kind != EmailOutboxKind.EmailChange && !SentToCurrentAddress())
                return (null, (EmailOutboxState.Superseded, "account-address-changed"));
            if (message.Kind is EmailOutboxKind.PasswordReset or EmailOutboxKind.Activation or EmailOutboxKind.EmailChange && !user.IsActive)
                return (null, (EmailOutboxState.Superseded, "account-deactivated"));

            // A new token for every attempt: the previous attempt's link (if it arrived after all) stops working.
            var raw = AccountTokenService.NewToken();
            var minted = await db.UserTokens
                .Where(t => t.Id == token.Id && t.UsedAt == null && t.RevokedAt == null && t.ExpiresAt > now)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.TokenHash, AccountTokenService.Hash(raw)));
            if (minted == 0)
                return (null, (EmailOutboxState.Superseded, "link-used-or-replaced"));

            var validFor = DisplayedValidity(remaining);
            var baseUrl = links.FrontendBaseUrl;
            var content = message.Kind switch
            {
                EmailOutboxKind.Verification => AccountEmails.Verification(firstName, AccountEmails.Link(baseUrl, AccountEmails.VerifyPath, raw), validFor),
                EmailOutboxKind.Activation => AccountEmails.Activation(firstName, user.UserName, AccountEmails.Link(baseUrl, AccountEmails.ActivatePath, raw), validFor),
                EmailOutboxKind.PasswordReset => AccountEmails.PasswordReset(firstName, AccountEmails.Link(baseUrl, AccountEmails.ResetPath, raw), validFor),
                _ => AccountEmails.EmailChangeConfirmation(firstName, AccountEmails.Link(baseUrl, AccountEmails.ConfirmEmailChangePath, raw), validFor),
            };
            return (content.ToOutgoing(message.Recipient, message.Kind), null);
        }

        EmailContent? notice = message.Kind switch
        {
            // Goes to the address the account had when the change was requested, even if it has changed since.
            EmailOutboxKind.EmailChangeNotice => AccountEmails.EmailChangeRequested(firstName, parameters.GetValueOrDefault("newEmail") ?? string.Empty),
            EmailOutboxKind.RegistrationAttempt when SentToCurrentAddress() => AccountEmails.RegistrationAttempt(firstName, links.FrontendBaseUrl),
            EmailOutboxKind.Accepted when user == null || SentToCurrentAddress() => AccountEmails.Accepted(firstName),
            EmailOutboxKind.RegistrationAttempt or EmailOutboxKind.Accepted => null,
            _ => throw new InvalidOperationException("Unknown outbox kind."),
        };
        return notice == null
            ? (null, (EmailOutboxState.Superseded, "account-address-changed"))
            : (notice.ToOutgoing(message.Recipient, message.Kind), null);
    }

    /// <summary>What the e-mail says about validity: never more than is really left.</summary>
    public static TimeSpan DisplayedValidity(TimeSpan remaining)
    {
        if (remaining >= TimeSpan.FromHours(1))
            return TimeSpan.FromHours(Math.Floor((remaining + TimeSpan.FromMinutes(2)).TotalHours));
        return TimeSpan.FromMinutes(Math.Max(1, Math.Floor((remaining + TimeSpan.FromSeconds(30)).TotalMinutes)));
    }

    // ── Housekeeping and visibility ──────────────────────────────────────────

    public Task<int> CleanupAsync()
    {
        var cutoff = Now.AddDays(-Math.Max(1, Options.RetentionDays));
        return db.EmailOutbox
            .Where(m => m.CompletedAt != null && m.CompletedAt < cutoff && EmailOutboxState.Finished.Contains(m.State))
            .ExecuteDeleteAsync();
    }

    public async Task<EmailOutboxSummary> SummaryAsync()
    {
        var now = Now;
        var byState = await db.EmailOutbox.GroupBy(m => m.State).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);
        var oldest = await db.EmailOutbox
            .Where(m => m.State == EmailOutboxState.Pending || m.State == EmailOutboxState.RetryScheduled || m.State == EmailOutboxState.Processing)
            .MinAsync(m => (DateTime?)m.CreatedAt);
        var since = now.AddHours(-24);
        var errors = await db.EmailOutbox
            .Where(m => m.LastError != null && (m.LastAttemptAt >= since || m.CompletedAt >= since))
            .GroupBy(m => m.LastError!).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);
        return new EmailOutboxSummary(byState, oldest == null ? null : Math.Round((now - oldest.Value).TotalMinutes, 1),
            errors, email.Providers, environment.EnvironmentName);
    }
}

/// <summary>Runs the outbox processor in the background of every web instance.</summary>
public sealed class EmailOutboxDispatcher(
    IServiceScopeFactory scopes, EmailOutboxSignal signal, EmailSettings settings, ILogger<EmailOutboxDispatcher> logger)
    : BackgroundService
{
    private static readonly TimeSpan FastWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = TimeSpan.FromSeconds(Math.Clamp(settings.Outbox.PollSeconds, 1, 300));
        var nextCleanup = DateTime.UtcNow.AddMinutes(1);
        var failures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using (var scope = scopes.CreateScope())
                {
                    var processor = scope.ServiceProvider.GetRequiredService<EmailOutboxProcessor>();
                    await processor.ProcessDueAsync(stoppingToken);
                    if (DateTime.UtcNow >= nextCleanup)
                    {
                        var removed = await processor.CleanupAsync();
                        if (removed > 0) logger.LogInformation("Removed {Count} finished outbox e-mail record(s) past retention.", removed);
                        nextCleanup = DateTime.UtcNow + CleanupInterval;
                    }
                }
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The database may be briefly unavailable: keep the application running, try again later.
                failures++;
                if (failures <= 3 || failures % 20 == 0)
                    logger.LogError("The e-mail outbox could not be processed ({Error}); it is tried again.", ex.GetType().Name);
            }

            try
            {
                if (signal.RecentlySignalled(FastWindow))
                    await Task.Delay(FastInterval, stoppingToken);
                else
                    await signal.WaitAsync(failures > 0 ? TimeSpan.FromSeconds(Math.Min(60, 5 * failures)) : poll, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
