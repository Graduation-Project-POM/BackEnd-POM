using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MIO.API.Extensions;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO.Core.Settings;
using MIO.Infrastructure;
using MIO.Infrastructure.Maintenance;
using MIO.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>A scripted provider chain: what each provider answers, and every call made.</summary>
internal sealed class ScriptedEmailService(string[] providers, Func<string, OutgoingEmail, EmailDeliveryResult> answer) : IEmailService
{
    public ConcurrentQueue<(string Provider, OutgoingEmail Message)> Calls { get; } = new();
    public IReadOnlyList<string> Providers => providers;

    public Task<EmailDeliveryResult> DeliverAsync(OutgoingEmail message, string provider, CancellationToken cancellationToken)
    {
        Calls.Enqueue((provider, message));
        return Task.FromResult(answer(provider, message));
    }

    public Task<bool> SendEmailAsync(string toEmail, string subject, string body) => throw new NotSupportedException();
    public string AcceptedInMIOSubject() => "";
    public string AcceptedInMIOBody(string StudentName) => "";
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// The durable outbox (owner approval 2026-12-09): persistence, delivery at most through one
/// provider after an unknown result, retries, restart recovery, concurrent dispatchers, and
/// messages that must no longer be sent. Rows made here are due only "a day from now", so the
/// host's own background dispatcher (real time) never touches them; a processor with its own
/// clock handles them.
/// </summary>
[Collection(ApiCollection.Name)]
public class EmailOutboxTests(ApiFixture api)
{
    private static readonly TimeSpan Ahead = TimeSpan.FromDays(1);
    private DateTime Future => api.Factory.Clock.UtcNow + Ahead;

    private async Task<long> AddRowAsync(string kind, string recipient, int? userId = null, int? tokenId = null,
        Action<EmailOutboxMessage>? change = null, Dictionary<string, string>? parameters = null)
    {
        var row = new EmailOutboxMessage
        {
            Kind = kind, State = EmailOutboxState.Pending, Recipient = recipient, UserId = userId, UserTokenId = tokenId,
            Parameters = JsonSerializer.Serialize(parameters ?? new() { ["firstName"] = "Test" }),
            CreatedAt = Future, NextAttemptAt = Future, ExpiresAt = Future.AddDays(1),
        };
        change?.Invoke(row);
        await api.WithDbAsync(async db => { db.EmailOutbox.Add(row); await db.SaveChangesAsync(); });
        return row.Id;
    }

    private Task<EmailOutboxMessage> RowAsync(long id) =>
        api.WithDbAsync(db => db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Id == id));

    /// <summary>Runs a processor with its own clock (a day ahead, plus <paramref name="extra"/>) and the given provider chain.</summary>
    private async Task<int> ProcessAsync(IEmailService email, TimeSpan? extra = null, EmailSettings? settings = null, string environment = "Testing")
    {
        using var scope = api.Factory.Services.CreateScope();
        var processor = new EmailOutboxProcessor(
            scope.ServiceProvider.GetRequiredService<AppDbContext>(), email,
            settings ?? scope.ServiceProvider.GetRequiredService<EmailSettings>(),
            scope.ServiceProvider.GetRequiredService<AccountLinkSettings>(),
            new FixedClock(new DateTimeOffset(Future + TimeSpan.FromMinutes(1) + (extra ?? TimeSpan.Zero))),
            new TestEnv(environment), NullLogger<EmailOutboxProcessor>.Instance);
        return await processor.ProcessDueAsync(CancellationToken.None);
    }

    private sealed class TestEnv(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static string Address() => $"outbox{Guid.NewGuid():N}"[..20] + "@example.test";

    [Fact]
    public async Task A_recovery_request_is_stored_with_its_token_row_and_no_usable_token_then_delivered_once()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var before = await api.WithDbAsync(db => db.EmailOutbox.MaxAsync(m => (long?)m.Id)) ?? 0;

        Assert.Equal(HttpStatusCode.OK, (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/forgot-password", new { email = user.Email })).StatusCode);
        var mail = await api.Factory.Email.WaitForAsync(user.Email, "Reset your password");
        Assert.NotNull(mail);
        var token = FakeEmailService.TokenIn(mail!);

        var row = await api.WithDbAsync(db => db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Id > before && m.UserId == user.UserId));
        Assert.Equal(EmailOutboxKind.PasswordReset, row.Kind);
        Assert.Equal(EmailOutboxState.Sent, row.State);
        Assert.Null(row.Parameters);                                   // nothing kept once delivered
        Assert.NotNull(row.UserTokenId);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(row));    // the outbox never held the token

        // The stored hash is the hash of the delivered token (made at delivery time).
        var stored = await api.WithDbAsync(db => db.UserTokens.AsNoTracking().SingleAsync(t => t.Id == row.UserTokenId));
        Assert.Equal(AccountTokenService.Hash(token), stored.TokenHash);
        Assert.Equal(1, api.Factory.Email.CountTo(user.Email));

        // The plain-text alternative exists in the delivered message (the fake records the HTML only, so build it again).
        var (_, _, text) = AccountEmails.PasswordReset("x", "https://app.tests.pmo.local/reset-password?token=T", TimeSpan.FromMinutes(30));
        Assert.Contains("https://app.tests.pmo.local/reset-password?token=T", text);
        Assert.DoesNotContain("<", text);
    }

    private static string TokenOf(OutgoingEmail message) =>
        Regex.Match(message.Html, @"[?&]token=([A-Za-z0-9_\-]+)").Groups[1].Value;

    [Fact]
    public async Task An_unknown_result_is_retried_later_with_a_new_token_so_only_the_newest_link_works()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var token = new UserToken
        {
            UserId = user.UserId, Purpose = UserTokenPurpose.PasswordReset, TokenHash = AccountTokenService.Hash(AccountTokenService.NewToken()),
            Email = user.Email, CreatedAt = Future, ExpiresAt = Future.AddMinutes(30),
        };
        await api.WithDbAsync(async db => { db.UserTokens.Add(token); await db.SaveChangesAsync(); });
        var id = await AddRowAsync(EmailOutboxKind.PasswordReset, user.Email, user.UserId, token.Id);

        var attempt = 0;
        var email = new ScriptedEmailService([EmailSettings.ProviderBrevo, EmailSettings.ProviderSmtp], (p, m) =>
            m.To != user.Email ? EmailDeliveryResult.Delivered(p, null)
            : ++attempt == 1 ? EmailDeliveryResult.Ambiguous(p, "brevo-timeout")
            : EmailDeliveryResult.Delivered(p, "brevo-2"));

        await ProcessAsync(email);
        var row = await RowAsync(id);
        Assert.Equal(EmailOutboxState.RetryScheduled, row.State);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.ProviderPinned);
        Assert.Equal("brevo-timeout", row.LastError);
        Assert.True(row.NextAttemptAt > Future + TimeSpan.FromMinutes(1), "a retry must wait");

        // Later: delivered again (same provider), with a token made for this attempt.
        await ProcessAsync(email, extra: TimeSpan.FromMinutes(5));
        var calls = email.Calls.Where(c => c.Message.To == user.Email).ToList();
        Assert.Equal(2, calls.Count);
        Assert.All(calls, c => Assert.Equal(EmailSettings.ProviderBrevo, c.Provider));
        var first = TokenOf(calls[0].Message);
        var second = TokenOf(calls[1].Message);
        Assert.NotEqual(first, second);

        var row2 = await RowAsync(id);
        Assert.Equal(EmailOutboxState.Sent, row2.State);
        Assert.Equal("brevo-2", row2.ProviderMessageId);

        // If the first copy arrived after all, its link does not work; the newest one does.
        var anonymous = api.Data.AnonymousClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.PostAsJsonAsync("/Auth/reset-password", new { token = first, newPassword = "A-New-Passw0rd-After-Retry" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/Auth/reset-password", new { token = second, newPassword = "A-New-Passw0rd-After-Retry" })).StatusCode);
    }

    [Fact]
    public async Task An_interrupted_delivery_is_resumed_after_a_restart_through_the_same_provider_only()
    {
        var to = Address();
        var id = await AddRowAsync(EmailOutboxKind.Accepted, to, change: r =>
        {
            // As left by a process that stopped while handing the message to Brevo.
            r.State = EmailOutboxState.Processing;
            r.Provider = EmailSettings.ProviderBrevo;
            r.Attempts = 1;
            r.LeaseId = Guid.NewGuid();
            r.LeaseUntil = r.NextAttemptAt.AddMinutes(-1);
        });
        var email = new ScriptedEmailService([EmailSettings.ProviderBrevo, EmailSettings.ProviderSmtp],
            (p, _) => EmailDeliveryResult.Delivered(p, "msg-1"));

        await ProcessAsync(email);

        var row = await RowAsync(id);
        Assert.Equal(EmailOutboxState.Sent, row.State);
        Assert.True(row.ProviderPinned);
        Assert.Equal(2, row.Attempts);
        Assert.Equal("msg-1", row.ProviderMessageId);
        Assert.All(email.Calls.Where(c => c.Message.To == to), c => Assert.Equal(EmailSettings.ProviderBrevo, c.Provider));
    }

    [Fact]
    public async Task An_unknown_result_is_never_retried_through_the_fallback_but_a_certain_failure_is()
    {
        var ambiguous = await AddRowAsync(EmailOutboxKind.Accepted, Address());
        var refused = await AddRowAsync(EmailOutboxKind.Accepted, Address());
        var email = new ScriptedEmailService([EmailSettings.ProviderBrevo, EmailSettings.ProviderSmtp], (p, m) =>
            p == EmailSettings.ProviderSmtp ? EmailDeliveryResult.Delivered(p, "smtp-1")
            : m.To == RowRecipient(ambiguous) ? EmailDeliveryResult.Ambiguous(p, "brevo-timeout")
            : EmailDeliveryResult.NotSent(p, "brevo-connect:ConnectionError"));
        recipients[ambiguous] = (await RowAsync(ambiguous)).Recipient;

        await ProcessAsync(email);

        var a = await RowAsync(ambiguous);
        Assert.Equal(EmailOutboxState.RetryScheduled, a.State);
        Assert.True(a.ProviderPinned);
        Assert.Equal(EmailSettings.ProviderBrevo, a.Provider);
        Assert.DoesNotContain(email.Calls, c => c.Message.To == a.Recipient && c.Provider == EmailSettings.ProviderSmtp);

        var r = await RowAsync(refused);
        Assert.Equal(EmailOutboxState.Sent, r.State);
        Assert.Equal(EmailSettings.ProviderSmtp, r.Provider);
        Assert.Equal("smtp-1", r.ProviderMessageId);

        // The pinned message's next attempt again uses Brevo only.
        await ProcessAsync(email, extra: TimeSpan.FromHours(2));
        Assert.All(email.Calls.Where(c => c.Message.To == a.Recipient), c => Assert.Equal(EmailSettings.ProviderBrevo, c.Provider));
    }

    private readonly Dictionary<long, string> recipients = new();
    private string RowRecipient(long id) => recipients.TryGetValue(id, out var r) ? r : "";

    [Fact]
    public async Task Rejections_fail_quota_waits_as_asked_and_attempts_run_out()
    {
        var rejected = await AddRowAsync(EmailOutboxKind.Accepted, Address());
        var quota = await AddRowAsync(EmailOutboxKind.Accepted, Address());
        var exhausted = await AddRowAsync(EmailOutboxKind.Accepted, Address(), change: r => r.Attempts = 7);
        var rows = new[] { rejected, quota, exhausted };
        var byRecipient = new Dictionary<string, long>();
        foreach (var id in rows) byRecipient[(await RowAsync(id)).Recipient] = id;

        var email = new ScriptedEmailService([EmailSettings.ProviderBrevo], (p, m) => byRecipient[m.To] switch
        {
            var id when id == rejected => EmailDeliveryResult.Rejected(p, "brevo-400"),
            var id when id == quota => EmailDeliveryResult.NotSent(p, "brevo-402-quota", TimeSpan.FromHours(2)),
            _ => EmailDeliveryResult.NotSent(p, "brevo-429-rate-limited"),
        });
        await ProcessAsync(email);

        var r1 = await RowAsync(rejected);
        Assert.Equal(EmailOutboxState.Failed, r1.State);
        Assert.Equal("brevo-400", r1.LastError);
        Assert.Null(r1.Parameters);

        var r2 = await RowAsync(quota);
        Assert.Equal(EmailOutboxState.RetryScheduled, r2.State);
        Assert.True(r2.NextAttemptAt >= Future + TimeSpan.FromHours(2), "the provider's wait was not respected");
        Assert.False(r2.ProviderPinned);                                  // certainly not sent: any provider may try next

        var r3 = await RowAsync(exhausted);
        Assert.Equal(EmailOutboxState.Failed, r3.State);                 // 8th attempt was the last
        Assert.StartsWith("attempts-exhausted", r3.LastError);
    }

    [Fact]
    public async Task Concurrent_dispatchers_deliver_each_message_exactly_once()
    {
        var ids = new List<long>();
        for (var i = 0; i < 24; i++) ids.Add(await AddRowAsync(EmailOutboxKind.Accepted, Address()));
        var recipientsOfRows = new HashSet<string>();
        foreach (var id in ids) recipientsOfRows.Add((await RowAsync(id)).Recipient);

        var email = new ScriptedEmailService([EmailSettings.ProviderBrevo], (p, _) =>
        {
            Thread.Sleep(5);
            return EmailDeliveryResult.Delivered(p, null);
        });
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ProcessAsync(email))));

        var delivered = email.Calls.Where(c => recipientsOfRows.Contains(c.Message.To)).GroupBy(c => c.Message.To).ToList();
        Assert.Equal(24, delivered.Count);
        Assert.All(delivered, g => Assert.Single(g));
        foreach (var id in ids) Assert.Equal(EmailOutboxState.Sent, (await RowAsync(id)).State);
    }

    [Fact]
    public async Task A_slow_batch_keeps_its_lease_so_another_instance_never_sends_the_same_message_again()
    {
        // Three messages, due before anything else, claimed together by instance A (lease 30 s).
        var ids = new List<long>();
        for (var i = 0; i < 3; i++)
            ids.Add(await AddRowAsync(EmailOutboxKind.Accepted, Address(), change: r => r.NextAttemptAt = Future - TimeSpan.FromHours(1)));
        var recipients = new List<string>();
        foreach (var id in ids) recipients.Add((await RowAsync(id)).Recipient);

        var settings = new EmailSettings { Outbox = new EmailOutboxSettings { LeaseSeconds = 30, BatchSize = 3 } };
        var clock = new FixedClock(new DateTimeOffset(Future + TimeSpan.FromMinutes(1)));
        async Task<int> RunAsync(IEmailService email)
        {
            using var scope = api.Factory.Services.CreateScope();
            return await new EmailOutboxProcessor(
                scope.ServiceProvider.GetRequiredService<AppDbContext>(), email, settings,
                scope.ServiceProvider.GetRequiredService<AccountLinkSettings>(), clock,
                new TestEnv("Testing"), NullLogger<EmailOutboxProcessor>.Instance).ProcessDueAsync(CancellationToken.None);
        }

        var b = new ScriptedEmailService([EmailSettings.ProviderBrevo], (p, _) => EmailDeliveryResult.Delivered(p, null));
        var aCalls = 0;
        var a = new ScriptedEmailService([EmailSettings.ProviderBrevo], (p, _) =>
        {
            aCalls++;
            if (aCalls == 1) clock.Now += TimeSpan.FromSeconds(40);   // the first send is slow: the batch's claim lease has run out
            if (aCalls == 2) Task.Run(() => RunAsync(b)).GetAwaiter().GetResult();   // instance B looks for interrupted work meanwhile
            return EmailDeliveryResult.Delivered(p, null);
        });
        await RunAsync(a);

        // B may take over the message A had not started yet, never the one A is sending.
        var all = a.Calls.Concat(b.Calls).Where(c => recipients.Contains(c.Message.To)).GroupBy(c => c.Message.To).ToList();
        Assert.Equal(3, all.Count);
        Assert.All(all, g => Assert.Single(g));
        var sentByADuringB = a.Calls.Where(c => recipients.Contains(c.Message.To)).ElementAt(1).Message.To;
        Assert.DoesNotContain(b.Calls, c => c.Message.To == sentByADuringB);
        foreach (var id in ids) Assert.Equal(EmailOutboxState.Sent, (await RowAsync(id)).State);
    }

    [Fact]
    public async Task Links_that_were_replaced_used_or_nearly_expired_and_changed_addresses_are_not_sent()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        async Task<int> TokenAsync(Action<UserToken> change)
        {
            var t = new UserToken
            {
                UserId = user.UserId, Purpose = UserTokenPurpose.PasswordReset, TokenHash = AccountTokenService.Hash(AccountTokenService.NewToken()),
                Email = user.Email, CreatedAt = Future, ExpiresAt = Future.AddMinutes(30),
            };
            change(t);
            await api.WithDbAsync(async db => { db.UserTokens.Add(t); await db.SaveChangesAsync(); });
            return t.Id;
        }

        var revoked = await AddRowAsync(EmailOutboxKind.PasswordReset, user.Email, user.UserId, await TokenAsync(t => t.RevokedAt = Future));
        var used = await AddRowAsync(EmailOutboxKind.PasswordReset, user.Email, user.UserId, await TokenAsync(t => t.UsedAt = Future));
        var nearlyExpired = await AddRowAsync(EmailOutboxKind.PasswordReset, user.Email, user.UserId, await TokenAsync(t => t.ExpiresAt = Future.AddMinutes(2)));
        var oldAddress = await AddRowAsync(EmailOutboxKind.PasswordReset, "previous" + user.Email, user.UserId,
            await TokenAsync(t => t.Email = "previous" + user.Email));
        var missingAccount = await AddRowAsync(EmailOutboxKind.RegistrationAttempt, Address(), userId: int.MaxValue);

        var email = new ScriptedEmailService([EmailSettings.ProviderBrevo], (p, _) => EmailDeliveryResult.Delivered(p, null));
        await ProcessAsync(email);

        Assert.DoesNotContain(email.Calls, c => c.Message.To.EndsWith(user.Email));
        Assert.Equal(EmailOutboxState.Superseded, (await RowAsync(revoked)).State);
        Assert.Equal(EmailOutboxState.Superseded, (await RowAsync(used)).State);
        Assert.Equal(EmailOutboxState.Expired, (await RowAsync(nearlyExpired)).State);
        Assert.Equal(EmailOutboxState.Superseded, (await RowAsync(oldAddress)).State);
        Assert.Equal(EmailOutboxState.Superseded, (await RowAsync(missingAccount)).State);
    }

    [Fact]
    public async Task A_delayed_link_states_only_the_validity_that_is_really_left()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var token = new UserToken
        {
            UserId = user.UserId, Purpose = UserTokenPurpose.PasswordReset, TokenHash = AccountTokenService.Hash(AccountTokenService.NewToken()),
            Email = user.Email, CreatedAt = Future, ExpiresAt = Future.AddMinutes(30),
        };
        await api.WithDbAsync(async db => { db.UserTokens.Add(token); await db.SaveChangesAsync(); });
        var id = await AddRowAsync(EmailOutboxKind.PasswordReset, user.Email, user.UserId, token.Id);

        var email = new ScriptedEmailService([EmailSettings.ProviderBrevo], (p, _) => EmailDeliveryResult.Delivered(p, null));
        await ProcessAsync(email, extra: TimeSpan.FromMinutes(19));   // 20 minutes late in total

        var sent = Assert.Single(email.Calls, c => c.Message.To == user.Email).Message;
        Assert.Contains("valid for 10 minutes", sent.Html);
        Assert.Contains("valid for 10 minutes", sent.Text);
        Assert.Equal(EmailOutboxState.Sent, (await RowAsync(id)).State);
    }

    [Fact]
    public async Task Outside_production_a_real_provider_reaches_only_allowed_recipients()
    {
        var allowed = $"ok{Guid.NewGuid():N}"[..12] + "@allowed.test";
        var other = Address();
        var a = await AddRowAsync(EmailOutboxKind.Accepted, allowed);
        var b = await AddRowAsync(EmailOutboxKind.Accepted, other);
        var settings = new EmailSettings
        {
            Provider = "Brevo", SenderEmail = "no-reply@example.test", Brevo = { ApiKey = "synthetic" }, AllowedRecipients = ["@allowed.test"],
        };
        var email = new ScriptedEmailService([EmailSettings.ProviderBrevo], (p, _) => EmailDeliveryResult.Delivered(p, null));

        await ProcessAsync(email, settings: settings, environment: "Development");

        Assert.Equal(EmailOutboxState.Sent, (await RowAsync(a)).State);
        Assert.Equal(EmailOutboxState.Suppressed, (await RowAsync(b)).State);
        Assert.DoesNotContain(email.Calls, c => c.Message.To == other);
    }

    [Fact]
    public async Task Finished_messages_are_removed_after_the_retention_period_and_waiting_ones_are_kept()
    {
        var old = await AddRowAsync(EmailOutboxKind.Accepted, Address(), change: r =>
        {
            r.State = EmailOutboxState.Sent;
            r.CompletedAt = DateTime.UtcNow.AddDays(-40);
        });
        var waiting = await AddRowAsync(EmailOutboxKind.Accepted, Address());

        using (var scope = api.Factory.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<EmailOutboxProcessor>().CleanupAsync() >= 1);

        Assert.False(await api.WithDbAsync(db => db.EmailOutbox.AnyAsync(m => m.Id == old)));
        Assert.True(await api.WithDbAsync(db => db.EmailOutbox.AnyAsync(m => m.Id == waiting)));
    }

    [Fact]
    public async Task The_summary_for_operators_contains_counts_only()
    {
        var to = Address();
        await AddRowAsync(EmailOutboxKind.Accepted, to);
        using var scope = api.Factory.Services.CreateScope();
        var summary = await scope.ServiceProvider.GetRequiredService<EmailOutboxProcessor>().SummaryAsync();
        var json = JsonSerializer.Serialize(summary);
        Assert.True(summary.ByState.GetValueOrDefault(EmailOutboxState.Pending) >= 1);
        Assert.DoesNotContain(to, json);
        Assert.DoesNotContain("@", json);
    }

    [Fact]
    public async Task Only_administrators_see_the_delivery_status_and_it_holds_no_addresses()
    {
        var to = Address();
        await AddRowAsync(EmailOutboxKind.Accepted, to);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        var response = await admin.GetAsync("/Admin/email-outbox");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("byState", body);
        Assert.DoesNotContain(to, body);
        Assert.DoesNotContain("@", body);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync("/Admin/email-outbox")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().GetAsync("/Admin/email-outbox")).StatusCode);
    }

    [Fact]
    public async Task Accepting_a_student_writes_one_message_in_the_same_transaction()
    {
        var student = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == student.UserId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.EmailVerifiedAt, DateTime.UtcNow)));
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => admin.PatchAsync($"/Student/{student.StudentId}/accept", null)));
        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode));

        Assert.NotNull(await api.Factory.Email.WaitForAsync(student.Email, "Accepted in PMO"));
        Assert.Equal(1, await api.WithDbAsync(db => db.EmailOutbox.CountAsync(m => m.UserId == student.UserId && m.Kind == EmailOutboxKind.Accepted)));
        Assert.Equal(1, api.Factory.Email.CountTo(student.Email));
    }
}

/// <summary>The real provider adapters, against stand-ins (nothing leaves the machine).</summary>
public class EmailProviderTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return await respond(request, cancellationToken);
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static EmailSettings Brevo() => new()
    {
        Provider = "Brevo", SenderEmail = "no-reply@example.test", SenderName = "PMO", ReplyTo = "support@example.test",
        Brevo = { ApiKey = "synthetic-brevo-key", TimeoutSeconds = 5 },
    };

    private static readonly OutgoingEmail Message = new("student@example.test", "Subject", "<p>Html</p>", "Plain text", "recovery");

    private static async Task<(EmailDeliveryResult Result, StubHandler Handler)> SendAsync(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond, EmailSettings? settings = null)
    {
        var handler = new StubHandler(respond);
        var service = new EmailService(NullLogger<EmailService>.Instance, settings ?? Brevo(), new Clients(handler));
        return (await service.DeliverAsync(Message, EmailSettings.ProviderBrevo, CancellationToken.None), handler);
    }

    private static HttpResponseMessage Status(int code, string body = "{}", Action<HttpResponseMessage>? change = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        change?.Invoke(response);
        return response;
    }

    [Fact]
    public async Task Brevo_receives_sender_both_bodies_reply_to_and_the_key_in_a_header_over_https()
    {
        var (result, handler) = await SendAsync((_, _) => Task.FromResult(Status(201, "{\"messageId\":\"<abc@example.test>\"}")));

        Assert.Equal(EmailDeliveryOutcome.Sent, result.Outcome);
        Assert.Equal("<abc@example.test>", result.ProviderMessageId);
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal("https://api.brevo.com/v3/smtp/email", request.RequestUri!.ToString());
        Assert.Equal("synthetic-brevo-key", request.Headers.GetValues("api-key").Single());
        Assert.DoesNotContain("synthetic-brevo-key", body);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("PMO", json.RootElement.GetProperty("sender").GetProperty("name").GetString());
        Assert.Equal("no-reply@example.test", json.RootElement.GetProperty("sender").GetProperty("email").GetString());
        Assert.Equal("Plain text", json.RootElement.GetProperty("textContent").GetString());
        Assert.Equal("<p>Html</p>", json.RootElement.GetProperty("htmlContent").GetString());
        Assert.Equal("support@example.test", json.RootElement.GetProperty("replyTo").GetProperty("email").GetString());
    }

    [Theory]
    [InlineData(401, EmailDeliveryOutcome.NotSent)]
    [InlineData(402, EmailDeliveryOutcome.NotSent)]
    [InlineData(403, EmailDeliveryOutcome.NotSent)]
    [InlineData(429, EmailDeliveryOutcome.NotSent)]
    [InlineData(400, EmailDeliveryOutcome.Rejected)]
    [InlineData(500, EmailDeliveryOutcome.Ambiguous)]
    [InlineData(502, EmailDeliveryOutcome.Ambiguous)]
    public async Task Brevo_answers_are_classified_so_retries_and_fallback_stay_safe(int status, EmailDeliveryOutcome expected)
    {
        var (result, _) = await SendAsync((_, _) => Task.FromResult(Status(status, "{\"code\":\"x\",\"message\":\"student@example.test\"}")));
        Assert.Equal(expected, result.Outcome);
        Assert.DoesNotContain("student@example.test", result.Detail ?? "");   // provider text is never copied
    }

    [Fact]
    public async Task Brevo_rate_limit_wait_is_taken_from_the_answer()
    {
        var (result, _) = await SendAsync((_, _) => Task.FromResult(Status(429, change: r => r.Headers.Add("x-sib-ratelimit-reset", "42"))));
        Assert.Equal(TimeSpan.FromSeconds(42), result.RetryAfter);
    }

    [Fact]
    public async Task Brevo_unreachable_is_certainly_not_sent_and_a_timeout_is_unknown()
    {
        var (refused, _) = await SendAsync((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        Assert.Equal(EmailDeliveryOutcome.NotSent, refused.Outcome);

        var (timeout, _) = await SendAsync(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return Status(201); });
        Assert.Equal(EmailDeliveryOutcome.Ambiguous, timeout.Outcome);
        Assert.Equal("brevo-timeout", timeout.Detail);
    }

    [Fact]
    public async Task Brevo_without_a_key_or_with_an_http_address_sends_nothing()
    {
        var noKey = Brevo(); noKey.Brevo.ApiKey = "";
        var (a, ha) = await SendAsync((_, _) => Task.FromResult(Status(201)), noKey);
        Assert.Equal(EmailDeliveryOutcome.NotSent, a.Outcome);
        Assert.Empty(ha.Requests);

        var plain = Brevo(); plain.Brevo.BaseUrl = "http://api.brevo.com";
        var (b, hb) = await SendAsync((_, _) => Task.FromResult(Status(201)), plain);
        Assert.Equal(EmailDeliveryOutcome.NotSent, b.Outcome);
        Assert.Empty(hb.Requests);
    }

    [Fact]
    public async Task Pickup_message_has_a_plain_text_alternative_reply_to_and_the_PMO_sender()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pmo-pickup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new EmailService(NullLogger<EmailService>.Instance, new EmailSettings
            {
                SenderEmail = "no-reply@example.test", SenderName = "PMO", ReplyTo = "support@example.test", PickupDirectory = folder,
            });
            Assert.Equal(EmailDeliveryOutcome.Sent, (await service.DeliverAsync(Message, EmailSettings.ProviderPickup, CancellationToken.None)).Outcome);
            var mime = await MimeKit.MimeMessage.LoadAsync(Assert.Single(Directory.GetFiles(folder, "*.eml")));
            Assert.Equal("PMO", mime.From.Mailboxes.Single().Name);
            Assert.Equal("support@example.test", mime.ReplyTo.Mailboxes.Single().Address);
            Assert.Equal("Plain text", mime.TextBody?.Trim());
            Assert.Equal("<p>Html</p>", mime.HtmlBody?.Trim());
            Assert.Equal("auto-generated", mime.Headers["Auto-Submitted"]);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Smtp_login_can_differ_from_the_sender_and_older_settings_still_work()
    {
        var separate = new EmailSettings { Provider = "Smtp", SenderEmail = "no-reply@example.test", Smtp = { Host = "smtp-relay.brevo.com", UserName = "login-123", Password = "p" } };
        Assert.Equal("login-123", separate.EffectiveSmtpUserName);
        Assert.Equal(587, separate.EffectiveSmtpPort);
        Assert.Equal(["Smtp"], separate.ProviderChain);

        var older = new EmailSettings { SenderEmail = "a@example.test", SenderPassword = "p", SmtpHost = "smtp.example.test", Port = 2525 };
        Assert.Equal("Smtp", older.EffectiveProvider);
        Assert.Equal("a@example.test", older.EffectiveSmtpUserName);
        Assert.Equal(2525, older.EffectiveSmtpPort);

        Assert.Equal("None", new EmailSettings { SmtpHost = "smtp.example.test" }.EffectiveProvider);   // no password: nothing configured
        Assert.Equal(["Brevo", "Smtp"], new EmailSettings { Provider = "brevo", Fallback = "smtp" }.ProviderChain);
        Assert.Empty(new EmailSettings().ProviderChain);
    }
}

/// <summary>Start-up refuses an incomplete or unsafe e-mail or CORS configuration (named by key, never value).</summary>
public class EmailConfigurationValidationTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static IConfiguration Config(Action<Dictionary<string, string?>>? change = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Server=db.example.invalid;Database=Any;Trusted_Connection=True",
            ["Jwt:Issuer"] = "issuer",
            ["Jwt:Audience"] = "audience",
            ["Jwt:lifetime"] = "15",
            ["Jwt:signingkey"] = new string('k', 32),
            ["Frontend:BaseUrl"] = "https://app.example.invalid",
            ["Cors:AllowedOrigins:0"] = "https://app.example.invalid",
            ["Email:Provider"] = "Brevo",
            ["Email:SenderEmail"] = "no-reply@example.test",
            ["Email:Brevo:ApiKey"] = "synthetic-secret-value",
        };
        change?.Invoke(values);
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static string? Error(IConfiguration config, string environment = "Production") =>
        Record.Exception(() => StartupConfigurationValidator.Validate(config, new Env(environment)))?.Message;

    [Fact]
    public void A_complete_production_configuration_starts() => Assert.Null(Error(Config()));

    [Fact]
    public void Smtp_as_primary_or_fallback_starts_when_complete()
    {
        Assert.Null(Error(Config(v => { v["Email:Fallback"] = "Smtp"; v["Email:Smtp:Host"] = "smtp-relay.brevo.com"; v["Email:Smtp:UserName"] = "login"; v["Email:Smtp:Password"] = "x"; })));
        Assert.Null(Error(Config(v => { v["Email:Provider"] = "Smtp"; v["Email:Smtp:Host"] = "smtp-relay.brevo.com"; v["Email:Smtp:Password"] = "x"; v["Email:Smtp:Port"] = "465"; v["Email:Smtp:Security"] = "SslOnConnect"; })));
    }

    [Theory]
    [InlineData("Email:Provider", "", "Email:Provider")]
    [InlineData("Email:Provider", "Gmail", "Email:Provider")]
    [InlineData("Email:Provider", "Pickup", "Email:Provider")]
    [InlineData("Email:Brevo:ApiKey", "", "Email:Brevo:ApiKey")]
    [InlineData("Email:Brevo:BaseUrl", "http://api.brevo.com", "Email:Brevo:BaseUrl")]
    [InlineData("Email:Outbox:LeaseSeconds", "40", "Email:Outbox:LeaseSeconds")]
    [InlineData("Email:SenderEmail", "", "Email:SenderEmail")]
    [InlineData("Email:SenderEmail", "not an address", "Email:SenderEmail")]
    [InlineData("Email:Fallback", "Brevo", "Email:Fallback")]
    [InlineData("Email:Fallback", "Smtp", "Email:Smtp:Host")]
    [InlineData("Cors:AllowedOrigins:0", "http://app.example.invalid", "Cors:AllowedOrigins")]
    [InlineData("Cors:AllowedOrigins:0", "https://other.example.invalid", "Frontend:BaseUrl")]
    public void Production_refuses_an_incomplete_or_unsafe_setting_and_names_it(string key, string value, string expected)
    {
        var error = Error(Config(v => v[key] = value));
        Assert.NotNull(error);
        Assert.Contains(expected, error);
        Assert.DoesNotContain("synthetic-secret-value", error);
    }

    [Fact]
    public void Production_refuses_unencrypted_smtp()
    {
        var error = Error(Config(v => { v["Email:Provider"] = "Smtp"; v["Email:Smtp:Host"] = "h"; v["Email:Smtp:Password"] = "x"; v["Email:Smtp:Security"] = "None"; }));
        Assert.Contains("Email:Smtp:Security", error);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    [InlineData("Staging")]
    public void Outside_production_a_real_provider_needs_an_allow_list(string environment)
    {
        var config = Config(v => v["ConnectionStrings:DefaultConnection"] = @"Server=(localdb)\MSSQLLocalDB;Database=Any;Trusted_Connection=True");
        Assert.Contains("Email:AllowedRecipients", Error(config, environment));
        var listed = Config(v =>
        {
            v["ConnectionStrings:DefaultConnection"] = @"Server=(localdb)\MSSQLLocalDB;Database=Any;Trusted_Connection=True";
            v["Email:AllowedRecipients:0"] = "@example.test";
        });
        Assert.DoesNotContain("Email:AllowedRecipients", Error(listed, environment) ?? "");
    }

    [Fact]
    public void Local_development_without_any_provider_still_starts() =>
        Assert.Null(Error(Config(v =>
        {
            v["ConnectionStrings:DefaultConnection"] = @"Server=(localdb)\MSSQLLocalDB;Database=Any;Trusted_Connection=True";
            v["Email:Provider"] = null;
            v["Email:Brevo:ApiKey"] = null;
        }), "Development"));
}

/// <summary>
/// The administrator recovery command (owner approval 2026-12-09). Runs only against this class's
/// own disposable database; the hosted database is never involved in tests.
/// </summary>
public class AdminRecoveryCommandTests(CliHost host) : IClassFixture<CliHost>
{
    private const string ConnectionVariable = "PMO_TEST_RECOVERY_CONNECTION";
    private const string OldPassword = "An-Old-Synthetic-Passw0rd";
    private const string NewPassword = "A-New-Synthetic-Passw0rd!";

    private PmoApiFactory F => host.Factory;

    private async Task<(int Code, string Output)> RunAsync(string[] args, params string?[] typed)
    {
        var env = new Dictionary<string, string?> { [ConnectionVariable] = F.Database.ConnectionString };
        var answers = new Queue<string?>(typed);
        using var output = new StringWriter();
        var code = await AdminRecovery.RunAsync(args, new StringReader(""), output,
            name => env.TryGetValue(name, out var v) ? v : null,
            _ => answers.Count > 0 ? answers.Dequeue() : null,
            hooks: Hooks);
        return (code, output.ToString());
    }

    private AdminRecovery.Hooks? Hooks;

    private string[] Args(params string[] extra) => ["--connection-env", ConnectionVariable, "--confirm-target", F.Database.Name, .. extra];

    private async Task<T> Db<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = F.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>Removes the "admin" account of this disposable database, its sessions and links first (restricted keys).</summary>
    private Task DeleteAdminAsync() => Db(async db =>
    {
        var ids = await db.Users.Where(u => u.UserName == AdminBootstrap.AdminUserName).Select(u => u.Id).ToListAsync();
        await db.UserSessions.Where(s => ids.Contains(s.UserId)).ExecuteDeleteAsync();
        await db.UserTokens.Where(t => ids.Contains(t.UserId)).ExecuteDeleteAsync();
        return await db.Users.Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync();
    });

    /// <summary>A fresh "admin" with a session, an unused recovery link and a waiting e-mail.</summary>
    private async Task<User> PrepareAdminAsync()
    {
        await DeleteAdminAsync();
        await Db(db => db.EmailOutbox.ExecuteDeleteAsync());
        var code = await AdminBootstrap.RunAsync(["--connection-env", ConnectionVariable, "--confirm-target", F.Database.Name, "--password-stdin"],
            new StringReader(OldPassword), TextWriter.Null, name => name == ConnectionVariable ? F.Database.ConnectionString : null);
        Assert.Equal(AdminBootstrap.ExitOk, code);
        var admin = await Db(db => db.Users.AsNoTracking().SingleAsync(u => u.UserName == AdminBootstrap.AdminUserName));

        Assert.Equal(HttpStatusCode.OK, (await host.Data.LoginRawAsync(admin.UserName, OldPassword)).StatusCode);
        await host.Data.AnonymousClient().PostAsJsonAsync("/Auth/forgot-password", new { email = admin.Email });
        await Db(async db =>
        {
            db.EmailOutbox.Add(new EmailOutboxMessage
            {
                Kind = EmailOutboxKind.RegistrationAttempt, State = EmailOutboxState.Pending, Recipient = admin.Email, UserId = admin.Id,
                CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow.AddDays(1), ExpiresAt = DateTime.UtcNow.AddDays(2),
            });
            return await db.SaveChangesAsync();
        });
        Assert.True(await Db(db => db.UserSessions.AnyAsync(s => s.UserId == admin.Id && s.RevokedAt == null)));
        Assert.True(await Db(db => db.UserTokens.AnyAsync(t => t.UserId == admin.Id && t.UsedAt == null && t.RevokedAt == null)));
        return admin;
    }

    private async Task AssertUnchangedAsync(User before)
    {
        var after = await Db(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == before.Id));
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.Email, after.Email);
        Assert.True(await Db(db => db.UserSessions.AnyAsync(s => s.UserId == before.Id && s.RevokedAt == null)));
        Assert.True(await Db(db => db.UserTokens.AnyAsync(t => t.UserId == before.Id && t.UsedAt == null && t.RevokedAt == null)));
        Assert.True(await Db(db => db.EmailOutbox.AnyAsync(m => m.UserId == before.Id && m.State == EmailOutboxState.Pending)));
        Assert.Equal(HttpStatusCode.OK, (await host.Data.LoginRawAsync(before.UserName, OldPassword)).StatusCode);
    }

    [Fact]
    public async Task Recovery_sets_the_password_corrects_the_address_and_ends_sessions_links_and_waiting_mail_keeping_the_account()
    {
        var before = await PrepareAdminAsync();
        const string corrected = "owner.recovery@example.test";

        var (code, output) = await RunAsync(Args("--password-prompt", "--set-email", "Owner.Recovery@example.test"), NewPassword, NewPassword);

        Assert.Equal(AdminRecovery.ExitOk, code);
        Assert.Contains("VERIFIED: password check passes; active sessions 0; unused links 0; id, user name, role, status and exemption unchanged.", output);
        Assert.DoesNotContain(NewPassword, output);
        Assert.DoesNotContain(OldPassword, output);
        Assert.DoesNotContain(F.Database.ConnectionString, output);
        Assert.DoesNotContain(corrected, output);                       // addresses are masked
        Assert.Contains("o***@example.test", output);

        var after = await Db(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == before.Id));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(AdminBootstrap.AdminUserName, after.UserName);
        Assert.Equal(Role.Admin, after.RoleID);
        Assert.True(after.IsActive);
        Assert.True(after.EmailVerificationExempt);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(before.FirstName, after.FirstName);
        Assert.Equal(corrected, after.Email);
        Assert.False(after.MustChangePassword);

        Assert.False(await Db(db => db.UserSessions.AnyAsync(s => s.UserId == before.Id && s.RevokedAt == null)));
        Assert.False(await Db(db => db.UserTokens.AnyAsync(t => t.UserId == before.Id && t.UsedAt == null && t.RevokedAt == null)));
        Assert.False(await Db(db => db.EmailOutbox.AnyAsync(m => m.UserId == before.Id &&
            (m.State == EmailOutboxState.Pending || m.State == EmailOutboxState.RetryScheduled))));

        Assert.Equal(HttpStatusCode.OK, (await host.Data.LoginRawAsync(AdminBootstrap.AdminUserName, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Data.LoginRawAsync(AdminBootstrap.AdminUserName, OldPassword)).StatusCode);

        // A recovery request now goes to the corrected address only.
        var sentToOld = F.Email.CountTo(before.Email);
        await host.Data.AnonymousClient().PostAsJsonAsync("/Auth/forgot-password", new { email = corrected });
        Assert.NotNull(await F.Email.WaitForAsync(corrected, "Reset your password"));
        await host.Data.AnonymousClient().PostAsJsonAsync("/Auth/forgot-password", new { email = before.Email });
        await Task.Delay(500);
        Assert.Equal(sentToOld, F.Email.CountTo(before.Email));
    }

    [Fact]
    public async Task Differing_confirmation_or_a_short_password_changes_nothing()
    {
        var before = await PrepareAdminAsync();

        var (mismatch, output) = await RunAsync(Args("--password-prompt"), NewPassword, NewPassword + "x");
        Assert.Equal(AdminRecovery.ExitPasswordRejected, mismatch);
        Assert.Contains("differ", output);

        var (tooShort, _) = await RunAsync(Args("--password-prompt"), "short", "short");
        Assert.Equal(AdminRecovery.ExitPasswordRejected, tooShort);

        await AssertUnchangedAsync(before);
    }

    [Fact]
    public async Task Wrong_or_protected_targets_and_command_line_secrets_are_refused_before_anything_is_read()
    {
        var before = await PrepareAdminAsync();

        Assert.Equal(AdminRecovery.ExitTargetRefused, (await RunAsync(["--connection-env", ConnectionVariable, "--confirm-target", "db86373", "--password-prompt"], NewPassword, NewPassword)).Code);
        Assert.Equal(AdminRecovery.ExitUsage, (await RunAsync(Args("--password", NewPassword))).Code);
        Assert.Equal(AdminRecovery.ExitUsage, (await RunAsync(Args())).Code);

        foreach (var forbidden in new[] { "db42154", "PMO_Demo", "MIO" })
        {
            var env = new Dictionary<string, string?> { ["C"] = $@"Server=(localdb)\MSSQLLocalDB;Database={forbidden};Trusted_Connection=True" };
            using var output = new StringWriter();
            var prompted = false;
            var code = await AdminRecovery.RunAsync(["--connection-env", "C", "--confirm-target", forbidden, "--password-prompt"],
                new StringReader(""), output, n => env.GetValueOrDefault(n), _ => { prompted = true; return NewPassword; });
            Assert.Equal(AdminRecovery.ExitTargetRefused, code);
            Assert.False(prompted, "the password was asked for before the target was refused");
        }

        await AssertUnchangedAsync(before);
    }

    [Fact]
    public async Task An_address_of_another_account_is_refused_and_nothing_changes()
    {
        var before = await PrepareAdminAsync();
        var other = await host.Data.CreateUserAsync(Role.Student);

        var (code, _) = await RunAsync(Args("--password-prompt", "--set-email", other.Email), NewPassword, NewPassword);

        Assert.Equal(AdminRecovery.ExitEmailInUse, code);
        await AssertUnchangedAsync(before);
    }

    [Fact]
    public async Task A_failure_before_commit_rolls_everything_back()
    {
        var before = await PrepareAdminAsync();
        Hooks = new AdminRecovery.Hooks { BeforeCommit = _ => throw new InvalidOperationException("simulated failure") };
        try
        {
            var (code, output) = await RunAsync(Args("--password-prompt", "--set-email", "rollback@example.test"), NewPassword, NewPassword);
            Assert.Equal(AdminRecovery.ExitFailed, code);
            Assert.Contains("Nothing was written", output);
        }
        finally
        {
            Hooks = null;
        }
        await AssertUnchangedAsync(before);
    }

    [Fact]
    public async Task A_dry_run_shows_the_changes_and_writes_nothing()
    {
        var before = await PrepareAdminAsync();

        var (code, output) = await RunAsync(Args("--dry-run", "--set-email", "dry.run@example.test"));

        Assert.Equal(AdminRecovery.ExitOk, code);
        Assert.Contains("DRY RUN PASSED", output);
        Assert.Contains("-> d***@example.test", output);
        Assert.Contains("1 active session(s) ended", output);
        await AssertUnchangedAsync(before);
    }

    [Fact]
    public async Task Without_an_admin_account_nothing_is_created()
    {
        await DeleteAdminAsync();

        var (code, _) = await RunAsync(Args("--password-prompt"), NewPassword, NewPassword);

        Assert.Equal(AdminRecovery.ExitNoAdmin, code);
        Assert.False(await Db(db => db.Users.AnyAsync(u => u.UserName == AdminBootstrap.AdminUserName)));
    }
}

/// <summary>
/// AddEmailOutbox on its own temporary LocalDB database: upgrade from the previous migration,
/// the schema and its constraints, rollback that leaves existing data alone, and re-apply.
/// </summary>
public class EmailOutboxMigrationTests
{
    private const string Previous = "20261206124629_AddGalleryPublication";
    private const string Outbox = "20261209181216_AddEmailOutbox";

    private static string Scalar(TestDatabase database, string sql)
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private static void Execute(TestDatabase database, string sql)
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static async Task MigrateAsync(DbContextOptions<AppDbContext> options, string target)
    {
        await using var db = new AppDbContext(options);
        await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db).MigrateAsync(target);
    }

    [Fact]
    public async Task Outbox_table_applies_on_top_of_existing_data_rolls_back_cleanly_and_re_applies()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            await MigrateAsync(options, Previous);
            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID, EmailVerificationExempt, MustChangePassword)
                VALUES ('Synthetic', 'Admin', 'a@example.test', 'syn.admin', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 1, 1, 0)
                """);
            const string users = "SELECT STRING_AGG(CONCAT(Id, ':', UserName, ':', Email, ':', RoleID), '|') FROM Users";
            var before = Scalar(database, users);

            await MigrateAsync(options, Outbox);
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.tables WHERE name = 'EmailOutbox'"));
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM EmailOutbox"));
            Assert.Equal("2", Scalar(database, "SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('EmailOutbox') AND name IN ('CK_EmailOutbox_State', 'CK_EmailOutbox_Attempts')"));
            Assert.Equal("3", Scalar(database, "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('EmailOutbox') AND name LIKE 'IX_EmailOutbox_%'"));
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('EmailOutbox') OR referenced_object_id = OBJECT_ID('EmailOutbox')"));
            Assert.Equal(before, Scalar(database, users));

            const string insert = "INSERT INTO EmailOutbox (Kind, State, Recipient, CreatedAt, ExpiresAt, NextAttemptAt, Attempts, ProviderPinned) VALUES ('accepted', '{0}', 'a@example.test', SYSUTCDATETIME(), DATEADD(hour, 1, SYSUTCDATETIME()), SYSUTCDATETIME(), {1}, 0)";
            Execute(database, string.Format(insert, "Pending", 0));
            Assert.Contains("CK_EmailOutbox_State", Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() => Execute(database, string.Format(insert, "Unknown", 0))).Message);
            Assert.Contains("CK_EmailOutbox_Attempts", Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() => Execute(database, string.Format(insert, "Pending", -1))).Message);

            // Rollback removes only the outbox (its rows are delivery work, not business data).
            await MigrateAsync(options, Previous);
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM sys.tables WHERE name = 'EmailOutbox'"));
            Assert.Equal(before, Scalar(database, users));
            Assert.Equal("0", Scalar(database, $"SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '{Outbox}'"));

            await MigrateAsync(options, Outbox);
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM EmailOutbox"));
            Assert.Equal(before, Scalar(database, users));
        }
        finally
        {
            database.Drop();
        }
    }
}