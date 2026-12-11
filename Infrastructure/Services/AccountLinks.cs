using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Interfaces;
using MIO.Core.Settings;

namespace MIO.Infrastructure.Services;

/// <summary>
/// Settings for the e-mailed account links. Everything is configurable; the numbers are
/// the approved defaults. Read fresh on each use, validated once at start-up.
/// </summary>
public sealed class AccountLinkSettings(IConfiguration configuration, IHostEnvironment environment)
{
    public const string DevelopmentFrontendUrl = "http://localhost:5173";

    public TimeSpan VerificationLifetime => TimeSpan.FromHours(Positive("AccountLinks:VerificationHours", 24));
    public TimeSpan ActivationLifetime => TimeSpan.FromHours(Positive("AccountLinks:ActivationHours", 72));
    public TimeSpan RecoveryLifetime => TimeSpan.FromMinutes(Positive("AccountLinks:RecoveryMinutes", 30));
    public int RequestsPerHour => Positive("AccountLinks:RequestsPerHour", 3);

    /// <summary>
    /// OD-65: after a registration attempt with details of an existing account, that
    /// account's owner is told at most once in this many hours (rolling). Separate from
    /// the limit for links a person requests themself.
    /// </summary>
    public TimeSpan RegistrationNoticeInterval => TimeSpan.FromHours(Positive("AccountLinks:RegistrationNoticeHours", 24));

    /// <summary>
    /// Where links point. Always taken from configuration — never from a request header,
    /// which an attacker could set to send a victim a link to a site of their own.
    /// </summary>
    public string FrontendBaseUrl
    {
        get
        {
            var configured = configuration["Frontend:BaseUrl"];
            if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('/');
            return environment.IsDevelopment() || environment.IsEnvironment(LocalDatabaseGuard.TestingEnvironment)
                ? DevelopmentFrontendUrl
                : throw new InvalidOperationException("Frontend:BaseUrl is not set.");
        }
    }

    public TimeSpan LifetimeOf(string purpose) => purpose switch
    {
        UserTokenPurpose.EmailVerification => VerificationLifetime,
        UserTokenPurpose.AccountActivation => ActivationLifetime,
        UserTokenPurpose.PasswordReset => RecoveryLifetime,
        // Confirming a new address is e-mail verification, so the approved verification
        // lifetime applies; there is no separate setting.
        UserTokenPurpose.EmailChange => VerificationLifetime,
        _ => throw new ArgumentOutOfRangeException(nameof(purpose))
    };

    private int Positive(string key, int fallback)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return int.TryParse(raw, out var value) && value > 0
            ? value
            : throw new InvalidOperationException($"{key} must be a positive whole number.");
    }

    /// <summary>Problems with these settings, named by key (never by value). Used at start-up.</summary>
    public static IEnumerable<string> Problems(IConfiguration configuration, IHostEnvironment environment)
    {
        foreach (var key in new[] { "AccountLinks:VerificationHours", "AccountLinks:ActivationHours", "AccountLinks:RecoveryMinutes", "AccountLinks:RequestsPerHour", "AccountLinks:RegistrationNoticeHours" })
        {
            var raw = configuration[key];
            if (!string.IsNullOrWhiteSpace(raw) && !(int.TryParse(raw, out var value) && value > 0))
                yield return $"{key} must be a positive whole number.";
        }

        var baseUrl = configuration["Frontend:BaseUrl"];
        var local = environment.IsDevelopment() || environment.IsEnvironment(LocalDatabaseGuard.TestingEnvironment);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            if (!local) yield return "Frontend:BaseUrl is not set (it is used to build the links sent by e-mail).";
        }
        else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            yield return "Frontend:BaseUrl must be an absolute http(s) address.";
        }
        else if (!local && uri.Scheme != Uri.UriSchemeHttps)
        {
            yield return "Frontend:BaseUrl must use https outside local development.";
        }
    }
}

/// <summary>
/// Creates and consumes the single-use tokens behind e-mailed links. The token itself is
/// returned once, to be put into the link; only its hash is stored.
/// </summary>
public sealed class AccountTokenService(AppDbContext db, TimeProvider time, AccountLinkSettings settings)
{
    private const int KeepEndedTokensDays = 30;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public static string Hash(string token) => Security.HashRefreshToken(token);

    /// <summary>
    /// Issues a new token and cancels the earlier unused ones it replaces, so asking again
    /// never leaves several valid links. Verification and activation both prove the e-mail
    /// address, so a new one of either kind cancels both kinds.
    /// </summary>
    /// <param name="forEmail">
    /// The address the link is sent to and therefore proves. Defaults to the account's
    /// current address; for an e-mail change it is the requested new address.
    /// </param>
    public async Task<string> IssueAsync(User user, string purpose, string? forEmail = null)
    {
        var now = Now;
        var replaced = purpose switch
        {
            UserTokenPurpose.PasswordReset => new[] { UserTokenPurpose.PasswordReset },
            // A newer change request replaces every older one of the account.
            UserTokenPurpose.EmailChange => new[] { UserTokenPurpose.EmailChange },
            _ => new[] { UserTokenPurpose.EmailVerification, UserTokenPurpose.AccountActivation },
        };

        await db.UserTokens
            .Where(t => t.UserId == user.Id && replaced.Contains(t.Purpose) && t.UsedAt == null && t.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)now));

        // Housekeeping for this account only.
        var cutoff = now.AddDays(-KeepEndedTokensDays);
        await db.UserTokens.Where(t => t.UserId == user.Id && t.ExpiresAt < cutoff).ExecuteDeleteAsync();

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        db.UserTokens.Add(new UserToken
        {
            UserId = user.Id,
            Purpose = purpose,
            TokenHash = Hash(token),
            Email = forEmail ?? user.Email,
            CreatedAt = now,
            ExpiresAt = now + settings.LifetimeOf(purpose),
        });
        await db.SaveChangesAsync();
        return token;
    }

    /// <summary>
    /// Uses up a token of exactly this purpose. Returns it when this call was the one that
    /// consumed it; null when it is unknown, of another purpose, expired, cancelled or
    /// already used — callers answer all of those identically. Call inside a transaction
    /// together with the change the token authorizes.
    /// </summary>
    public async Task<UserToken?> ConsumeAsync(string? token, string purpose)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) return null;

        var hash = Hash(token);
        var now = Now;
        var row = await db.UserTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash && t.Purpose == purpose);
        if (row == null) return null;

        var consumed = await db.UserTokens
            .Where(t => t.Id == row.Id && t.UsedAt == null && t.RevokedAt == null && t.ExpiresAt > now)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.UsedAt, (DateTime?)now));

        return consumed == 1 ? row : null;
    }

    /// <summary>
    /// The stored token of exactly this purpose, used or not, without changing it. Null
    /// for an unknown token or another purpose.
    /// </summary>
    public async Task<UserToken?> FindAsync(string? token, string purpose)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) return null;
        var hash = Hash(token);
        return await db.UserTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash && t.Purpose == purpose);
    }

    /// <summary>
    /// Whose token this is, without using it up. Used to take that account's lock before
    /// the token is consumed. Null for an unknown token or another purpose.
    /// </summary>
    public async Task<int?> OwnerOfAsync(string? token, string purpose)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) return null;
        var hash = Hash(token);
        return await db.UserTokens.AsNoTracking()
            .Where(t => t.TokenHash == hash && t.Purpose == purpose)
            .Select(t => (int?)t.UserId)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// One lock per account for everything that changes the account together with its link
    /// tokens (using a link; an administrator's edit; deleting the account). They all take
    /// it first, inside their transaction, so they run one after the other instead of
    /// locking the same rows in opposite order and deadlocking.
    /// </summary>
    public static Task LockAccountAsync(AppDbContext db, int userId)
    {
        var resource = $"pmo:account:{userId}";
        return db.Database.ExecuteSqlInterpolatedAsync($@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
IF @result < 0 THROW 51000, 'Could not acquire the account lock.', 1;");
    }

    public Task RevokeAllAsync(int userId, params string[] purposes)
    {
        var now = Now;
        return db.UserTokens
            .Where(t => t.UserId == userId && purposes.Contains(t.Purpose) && t.UsedAt == null && t.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)now));
    }
}

/// <summary>
/// Sends account e-mails after the request has been answered. That keeps the answer time
/// independent of the mail server, so it does not tell whether a message was sent.
/// Delivery is "at most once": a failure is logged (without the address) and not retried.
/// </summary>
public sealed class AccountMailer(IServiceScopeFactory scopes, ILogger<AccountMailer> logger)
{
    public void Queue(string to, string subject, string htmlBody, string kind)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IEmailService>().SendEmailAsync(to, subject, htmlBody);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An account e-mail ({Kind}) could not be sent.", kind);
            }
        });
    }
}

/// <summary>The texts of the account e-mails. Everything that comes from a person is HTML-encoded.</summary>
public static class AccountEmails
{
    public const string VerifyPath = "/verify-email";
    public const string ActivatePath = "/activate-account";
    public const string ResetPath = "/reset-password";
    public const string ConfirmEmailChangePath = "/confirm-email-change";

    public static string Link(string frontendBaseUrl, string path, string token) =>
        $"{frontendBaseUrl}{path}?token={Uri.EscapeDataString(token)}";

    // Every account e-mail is bilingual (owner decision 2026-12-09): an Arabic section first,
    // right to left, then the English section, left to right, then at most ONE action button.
    // The link (and so its token) appears exactly once; both languages refer to that button.
    // The subject starts with the Arabic text and keeps the English text unchanged after it.

    public static (string Subject, string Body) Verification(string firstName, string link, TimeSpan validFor) => Message(
        "تأكيد بريدك الإلكتروني", "Confirm your e-mail address", firstName,
        ar: [Text("يرجى تأكيد أن عنوان البريد الإلكتروني هذا يخصّك، باستخدام الزر أدناه."),
             ValidityAr(validFor),
             Text("يراجع أحد المسؤولين طلب تسجيلك بعد أن تؤكد عنوانك.")],
        en: [Text("Please confirm that this e-mail address belongs to you, using the button below."),
             ValidityEn(validFor),
             Text("Your registration is reviewed by an administrator after you have confirmed the address.")],
        action: (link, "تأكيد البريد الإلكتروني", "Confirm e-mail address"));

    /// <summary>
    /// The account's generated user name is included: sign-in accepts only the user name, and an
    /// account created by an administrator has no other way to learn it. No password is ever sent.
    /// </summary>
    public static (string Subject, string Body) Activation(string firstName, string userName, string link, TimeSpan validFor) => Message(
        "تفعيل حسابك", "Activate your account", firstName,
        ar: [Text("أُنشئ لك حساب. استخدم الزر أدناه لتأكيد عنوان بريدك الإلكتروني واختيار كلمة المرور."),
             UserNameBlock("اسم المستخدم الخاص بك", userName,
                 "ستحتاج إلى اسم المستخدم هذا مع كلمة المرور التي تختارها لتسجيل الدخول، فاحتفظ به."),
             ValidityAr(validFor)],
        en: [Text("An account has been created for you. Use the button below to confirm your e-mail address and choose your password."),
             UserNameBlock("Your user name", userName,
                 "You need this user name, together with the password you choose, to sign in. Please keep it."),
             ValidityEn(validFor)],
        action: (link, "تفعيل الحساب", "Activate account"));

    public static (string Subject, string Body) PasswordReset(string firstName, string link, TimeSpan validFor) => Message(
        "إعادة تعيين كلمة المرور", "Reset your password", firstName,
        ar: [Text("تلقّينا طلبًا لإعادة تعيين كلمة مرور حسابك. استخدم الزر أدناه لاختيار كلمة مرور جديدة."),
             ValidityAr(validFor),
             Text("إذا لم تطلب ذلك فيمكنك تجاهل هذه الرسالة؛ ستبقى كلمة مرورك كما هي.")],
        en: [Text("We received a request to reset the password of your account. Use the button below to choose a new password."),
             ValidityEn(validFor),
             Text("If you did not ask for this, you can ignore this message; your password stays as it is.")],
        action: (link, "اختيار كلمة مرور جديدة", "Choose a new password"));

    public static (string Subject, string Body) EmailChangeConfirmation(string firstName, string link, TimeSpan validFor) => Message(
        "تأكيد عنوان بريدك الإلكتروني الجديد", "Confirm your new e-mail address", firstName,
        ar: [Text("طلبتَ استخدام عنوان البريد الإلكتروني هذا لحسابك. يرجى تأكيد أنه يخصّك باستخدام الزر أدناه."),
             ValidityAr(validFor),
             Text("يبقى عنوانك الحالي مستخدمًا حتى تؤكد. بعد التأكيد سيُسجَّل خروجك من جميع الأجهزة وتسجّل الدخول من جديد.")],
        en: [Text("You asked to use this e-mail address for your account. Please confirm that it belongs to you, using the button below."),
             ValidityEn(validFor),
             Text("Your current address stays in use until you confirm. After confirming you will be signed out on all devices and sign in again.")],
        action: (link, "تأكيد العنوان الجديد", "Confirm new e-mail address"));

    /// <summary>Sent to the address the account has now, so its owner hears about a change they did not ask for.</summary>
    public static (string Subject, string Body) EmailChangeRequested(string firstName, string newEmail) => Message(
        "طُلب تغيير عنوان بريدك الإلكتروني", "A change of your e-mail address was requested", firstName,
        ar: [$"<p style=\"{P}\">طُلب تغيير عنوان البريد الإلكتروني لحسابك إلى {Ltr(newEmail, bold: true)}.</p>",
             Text("لم يتغيّر شيء بعد. يحدث التغيير فقط إذا فُتح الرابط المرسل إلى العنوان الجديد."),
             Text("إذا لم تكن أنت، فغيّر كلمة مرورك الآن وتواصل مع أحد المسؤولين.")],
        en: [$"<p style=\"{P}\">A request was made to change the e-mail address of your account to {Ltr(newEmail, bold: true)}.</p>",
             Text("Nothing has changed yet. The change happens only if the link sent to that new address is opened."),
             Text("If this was not you, change your password now and contact an administrator.")],
        action: null);

    public static (string Subject, string Body) RegistrationAttempt(string firstName, string frontendBaseUrl) => Message(
        "محاولة تسجيل ببياناتك", "Registration attempt with your details", firstName,
        ar: [Text("حاول شخص ما إنشاء حساب جديد باستخدام عنوان بريد إلكتروني أو رقم هاتف مسجَّل لحسابك."),
             Text("إذا كنت أنت: لديك حساب بالفعل. يمكنك تسجيل الدخول باستخدام الزر أدناه، أو استخدام «نسيت كلمة المرور» في صفحة تسجيل الدخول."),
             Text("إذا لم تكن أنت، فلا داعي لأي إجراء. لم يتغيّر حسابك.")],
        en: [Text("Someone tried to create a new account using an e-mail address or phone number that is already registered to your account."),
             Text("If this was you: you already have an account. You can sign in using the button below, or use \"Forgot password\" on the sign-in page."),
             Text("If this was not you, you do not need to do anything. Your account has not been changed.")],
        action: (frontendBaseUrl, "تسجيل الدخول", "Sign in"));

    /// <summary>A registration was accepted by an administrator (sent by <c>EmailService</c>).</summary>
    public static (string Subject, string Body) Accepted(string firstName) => Message(
        "تم قبولك في PMO", "Accepted in PMO", firstName,
        ar: [$"<p style=\"{P}\">يسعدنا إبلاغك بقبولك في برنامج التدريب الخاص بـ<strong>الأولمبياد الفلسطيني للرياضيات</strong>.</p>"],
        en: [$"<p style=\"{P}\">We are pleased to inform you that you have been accepted into the training program for the <strong>Palestinian Mathematics Olympiad</strong>.</p>"],
        action: null);

    // ── Layout ──────────────────────────────────────────────────────────────
    // Plain HTML with inline styles and layout tables, so it renders in common mail clients;
    // no images or external resources (nothing is fetched when the message is opened).

    private const string BrandColor = "#7A1E1E";
    private const string ArabicFont = "Tahoma, 'Segoe UI', Arial, sans-serif";
    private const string LatinFont = "'Segoe UI', Helvetica, Arial, sans-serif";
    private const string P = "margin:0 0 14px 0;font-size:15px;line-height:1.7;color:#2d2d2d;";

    private static string Text(string text) => $"<p style=\"{P}\">{WebUtility.HtmlEncode(text)}</p>";

    /// <summary>Text from a person inside a right-to-left paragraph: isolated, left to right.</summary>
    private static string Ltr(string text, bool bold = false)
    {
        var inner = $"<span dir=\"ltr\" style=\"unicode-bidi:isolate;\">{WebUtility.HtmlEncode(text)}</span>";
        return bold ? $"<strong>{inner}</strong>" : inner;
    }

    private static string UserNameBlock(string label, string userName, string explanation) => $"""
        <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="margin:0 0 14px 0;">
          <tr><td style="background:#f8f1f1;border-radius:6px;padding:12px 16px;">
            <p style="margin:0 0 6px 0;font-size:13px;color:#6b6b6b;">{WebUtility.HtmlEncode(label)}</p>
            <p style="margin:0 0 8px 0;font-size:18px;font-weight:bold;color:{BrandColor};">{Ltr(userName)}</p>
            <p style="margin:0;font-size:14px;line-height:1.6;color:#2d2d2d;">{WebUtility.HtmlEncode(explanation)}</p>
          </td></tr>
        </table>
        """;

    private static string ValidityAr(TimeSpan validFor) => Text(validFor.TotalHours >= 1
        ? $"يمكن استخدام الرابط مرة واحدة، وهو صالح لمدة {validFor.TotalHours:0} ساعة."
        : $"يمكن استخدام الرابط مرة واحدة، وهو صالح لمدة {validFor.TotalMinutes:0} دقيقة.");

    private static string ValidityEn(TimeSpan validFor) => Text(validFor.TotalHours >= 1
        ? $"The link can be used once and is valid for {validFor.TotalHours:0} hours."
        : $"The link can be used once and is valid for {validFor.TotalMinutes:0} minutes.");

    private static (string Subject, string Body) Message(
        string subjectAr, string subjectEn, string firstName,
        string[] ar, string[] en, (string Href, string LabelAr, string LabelEn)? action)
    {
        var name = WebUtility.HtmlEncode(firstName);
        var button = action is { } a ? $"""
                  <tr><td align="center" style="padding:4px 28px 28px 28px;">
                    <a href="{WebUtility.HtmlEncode(a.Href)}" style="display:inline-block;background:{BrandColor};color:#ffffff;text-decoration:none;font-weight:bold;font-size:15px;line-height:1.4;padding:12px 28px;border-radius:6px;">
                      <span dir="rtl" lang="ar" style="font-family:{ArabicFont};">{WebUtility.HtmlEncode(a.LabelAr)}</span>
                      &nbsp;·&nbsp;
                      <span dir="ltr" lang="en" style="font-family:{LatinFont};">{WebUtility.HtmlEncode(a.LabelEn)}</span>
                    </a>
                  </td></tr>
            """ : "";

        var body = $"""
            <!DOCTYPE html>
            <html lang="ar" dir="rtl">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>{WebUtility.HtmlEncode(subjectEn)}</title>
            </head>
            <body style="margin:0;padding:0;background:#f4f1f0;">
              <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="background:#f4f1f0;">
                <tr><td align="center" style="padding:24px 12px;">
                  <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="max-width:600px;background:#ffffff;border-radius:10px;border-top:5px solid {BrandColor};">
                    <tr><td align="center" style="padding:22px 28px 14px 28px;border-bottom:1px solid #eeeeee;">
                      <p dir="rtl" lang="ar" style="margin:0;font-family:{ArabicFont};font-size:18px;font-weight:bold;color:{BrandColor};">الأولمبياد الفلسطيني للرياضيات</p>
                      <p dir="ltr" lang="en" style="margin:4px 0 0 0;font-family:{LatinFont};font-size:13px;letter-spacing:0.5px;color:#6b6b6b;">Palestinian Mathematics Olympiad</p>
                    </td></tr>
                    <tr><td dir="rtl" lang="ar" align="right" style="padding:24px 28px 8px 28px;text-align:right;font-family:{ArabicFont};">
                      <p style="{P}">مرحبًا <strong>{name}</strong>،</p>
                      {string.Join("\n", ar)}
                      <p style="{P}">مع أطيب التحيات،<br>فريق الأولمبياد الفلسطيني للرياضيات</p>
                    </td></tr>
                    <tr><td style="padding:0 28px;"><div style="border-top:1px solid #eeeeee;height:1px;line-height:1px;font-size:1px;">&nbsp;</div></td></tr>
                    <tr><td dir="ltr" lang="en" align="left" style="padding:20px 28px 8px 28px;text-align:left;font-family:{LatinFont};">
                      <p style="{P}">Dear <strong>{name}</strong>,</p>
                      {string.Join("\n", en)}
                      <p style="{P}">Best regards,<br>The Palestinian Mathematics Olympiad Team</p>
                    </td></tr>
            {button}
                  </table>
                  <p style="margin:14px 0 0 0;font-family:{LatinFont};font-size:12px;color:#8a8a8a;">PMO · Palestinian Mathematics Olympiad</p>
                </td></tr>
              </table>
            </body>
            </html>
            """;
        return ($"{subjectAr} | {subjectEn} — Palestinian Mathematics Olympiad", body);
    }
}

/// <summary>
/// E-mail verification, account activation with password setup, and password recovery.
/// Anonymous callers always get the same answer whether or not an account exists.
/// </summary>
public sealed class AccountLinkService(
    AppDbContext db, TimeProvider time, AccountTokenService tokens, AccountLinkSettings settings,
    AccountMailer mailer, AccountThrottle throttle)
{
    public const string InvalidTokenCode = "INVALID_OR_EXPIRED_LINK";

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private static AppException InvalidLink() =>
        new(InvalidTokenCode, "This link is not valid any more. Please request a new one.", StatusCodes.Status400BadRequest);

    public static void EnsureAcceptablePassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8 || password.Length > 256)
            throw new AppException("WEAK_PASSWORD", "The password must be at least 8 characters long", StatusCodes.Status400BadRequest);
    }

    // ── Sending links ────────────────────────────────────────────────────────

    public async Task SendVerificationAsync(User user)
    {
        var token = await tokens.IssueAsync(user, UserTokenPurpose.EmailVerification);
        var (subject, body) = AccountEmails.Verification(
            user.FirstName, AccountEmails.Link(settings.FrontendBaseUrl, AccountEmails.VerifyPath, token), settings.VerificationLifetime);
        mailer.Queue(user.Email, subject, body, "verification");
    }

    /// <summary>
    /// OD-59. Somebody tried to register with an e-mail address or phone number that
    /// already belongs to this account. The owner is told at their own registered
    /// address — never at an address supplied in the request — and the message contains
    /// nothing from the request. At most one notice per account per interval (OD-65),
    /// however often it is attempted, so this cannot be used to flood someone's mailbox.
    /// </summary>
    public async Task NotifyOwnerOfRegistrationAttemptAsync(int ownerUserId)
    {
        // One notice per account per interval (24 hours by default), whether the attempt
        // used the address or the phone number, and however many arrive at once.
        if (!throttle.TryAllowNotice("registration-attempt", "user-id:" + ownerUserId, settings.RegistrationNoticeInterval))
            return;

        var owner = await db.Users.AsNoTracking()
            .Where(u => u.Id == ownerUserId && u.IsActive)
            .Select(u => new { u.Email, u.FirstName })
            .FirstOrDefaultAsync();
        if (owner == null) return;

        var (subject, body) = AccountEmails.RegistrationAttempt(owner.FirstName, settings.FrontendBaseUrl);
        mailer.Queue(owner.Email, subject, body, "registration-attempt");
    }

    public async Task SendActivationAsync(User user)
    {
        var token = await tokens.IssueAsync(user, UserTokenPurpose.AccountActivation);
        var (subject, body) = AccountEmails.Activation(
            user.FirstName, user.UserName, AccountEmails.Link(settings.FrontendBaseUrl, AccountEmails.ActivatePath, token), settings.ActivationLifetime);
        mailer.Queue(user.Email, subject, body, "activation");
    }

    /// <summary>
    /// Anonymous "send it again". Same answer and same limit for every address typed. A new
    /// link goes out only to an active account that still needs to prove its address, and
    /// it is of the kind that account was last sent (activation or verification).
    /// </summary>
    public async Task ResendForEmailAsync(string? email)
    {
        var normalized = Identifiers.Email(email);
        throttle.EnsureLinkRequestAllowed("resend", normalized, settings.RequestsPerHour);

        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == normalized);
        if (user == null || !user.IsActive || user.EmailVerifiedAt != null || user.EmailVerificationExempt)
            return;

        var lastKind = await db.UserTokens
            .Where(t => t.UserId == user.Id && t.Purpose != UserTokenPurpose.PasswordReset)
            .OrderByDescending(t => t.Id)
            .Select(t => t.Purpose)
            .FirstOrDefaultAsync();

        if (lastKind == UserTokenPurpose.AccountActivation)
            await SendActivationAsync(user);
        else
            await SendVerificationAsync(user);
    }

    /// <summary>An administrator sends (or re-sends) the activation link of an account that has not proven its address.</summary>
    public async Task SendActivationByAdminAsync(int userId)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId)
                   ?? throw new AppException("USER_NOT_FOUND", $"User with ID {userId} not found", StatusCodes.Status404NotFound);

        if (user.EmailVerifiedAt != null || user.EmailVerificationExempt)
            throw new AppException("ALREADY_ACTIVATED", "This account is already activated.", StatusCodes.Status409Conflict);

        // Deactivated accounts get nothing (as with resend and recovery). Only administrators
        // reach this, so saying why is no enumeration risk; reactivate the account first.
        if (!user.IsActive)
            throw new AppException(AccountAccess.Inactive, "This account is deactivated. Reactivate it before sending an activation link.", StatusCodes.Status409Conflict);

        throttle.EnsureLinkRequestAllowed("activation", "user-id:" + userId, settings.RequestsPerHour);
        await SendActivationAsync(user);
    }

    public async Task RequestPasswordResetAsync(string? email)
    {
        var normalized = Identifiers.Email(email);
        throttle.EnsureLinkRequestAllowed("recovery", normalized, settings.RequestsPerHour);

        // Deactivated accounts get nothing: recovery is not a way around deactivation.
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == normalized);
        if (user == null || !user.IsActive)
            return;

        var token = await tokens.IssueAsync(user, UserTokenPurpose.PasswordReset);
        var (subject, body) = AccountEmails.PasswordReset(
            user.FirstName, AccountEmails.Link(settings.FrontendBaseUrl, AccountEmails.ResetPath, token), settings.RecoveryLifetime);
        mailer.Queue(user.Email, subject, body, "recovery");
    }

    // ── Changing the e-mail address (OD-57) ──────────────────────────────────

    public const string EmailChangeRequested = "If this address can be used, we have sent a confirmation link to it. Your current address stays in use until you confirm.";

    /// <summary>
    /// Starts a change of the account's address. Nothing about the account changes here:
    /// the current address, its verification state and all sessions stay as they are. A
    /// link goes to the new address and a notice to the current one. The caller has already
    /// established who is asking (the owner with their password, or an administrator).
    ///
    /// The outcome is not reported back in detail: an address that is malformed is an
    /// error, but an address that already belongs to another account is answered like a
    /// usable one, so this cannot be used to find out which addresses are registered.
    /// </summary>
    public async Task RequestEmailChangeAsync(int userId, string? newEmail)
    {
        var address = (newEmail ?? string.Empty).Trim();
        if (address.Length is 0 or > 256 || !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(address) || address.Contains(' '))
            throw new AppException("INVALID_EMAIL", "Please enter a valid e-mail address.", StatusCodes.Status400BadRequest);

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId)
                   ?? throw new AppException("USER_NOT_FOUND", $"User with ID {userId} not found", StatusCodes.Status404NotFound);

        if (string.Equals(user.Email, address, StringComparison.OrdinalIgnoreCase))
            throw new AppException("EMAIL_UNCHANGED", "This is already the e-mail address of the account.", StatusCodes.Status400BadRequest);

        // The request-and-confirm workflow is for accounts whose current address is in use
        // (verified or exempt). One that never proved its address is corrected by an administrator.
        if (user.EmailVerifiedAt == null && !user.EmailVerificationExempt)
            throw new AppException("EMAIL_CHANGE_UNAVAILABLE", "This account has not confirmed its e-mail address yet.", StatusCodes.Status409Conflict);

        throttle.EnsureLinkRequestAllowed("email-change", "user-id:" + userId, settings.RequestsPerHour);

        // Deactivated accounts and addresses that are already taken: same answer, nothing sent.
        if (!user.IsActive || await db.Users.AnyAsync(u => u.Email == address && u.Id != userId))
            return;

        var token = await tokens.IssueAsync(user, UserTokenPurpose.EmailChange, forEmail: address);
        var (subject, body) = AccountEmails.EmailChangeConfirmation(
            user.FirstName, AccountEmails.Link(settings.FrontendBaseUrl, AccountEmails.ConfirmEmailChangePath, token), settings.VerificationLifetime);
        mailer.Queue(address, subject, body, "email-change");

        var (noticeSubject, noticeBody) = AccountEmails.EmailChangeRequested(user.FirstName, address);
        mailer.Queue(user.Email, noticeSubject, noticeBody, "email-change-notice");
    }

    /// <summary>
    /// Completes a change: in one transaction the token is used up, the address is checked
    /// again for uniqueness, replaced and marked as verified, every other pending link of
    /// the account is cancelled, and every session of the account is ended. Nobody is
    /// signed in by this. If anything fails, nothing changes — including the sessions.
    /// </summary>
    public async Task ConfirmEmailChangeAsync(string? token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockOwnerAsync(token, UserTokenPurpose.EmailChange);

        var used = await tokens.ConsumeAsync(token, UserTokenPurpose.EmailChange) ?? throw InvalidLink();
        var now = Now;

        int changed;
        try
        {
            changed = await db.Users
                .Where(u => u.Id == used.UserId && u.IsActive &&
                            !db.Users.Any(other => other.Email == used.Email && other.Id != used.UserId))
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Email, used.Email)
                    .SetProperty(x => x.EmailVerifiedAt, (DateTime?)now)
                    .SetProperty(x => x.LastUpdatedAt, now));
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2601 or 2627)
        {
            changed = 0;   // another account took the address at this very moment (unique index)
        }

        // Deactivated since the request, or the address is no longer free: the link is dead
        // and the transaction is rolled back, so the account is exactly as before.
        if (changed == 0)
            throw InvalidLink();

        await db.UserTokens
            .Where(t => t.UserId == used.UserId && t.UsedAt == null && t.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)now));

        await MIO.Infrastructure.Services.SessionRevocation.RevokeAllAsync(db, used.UserId, SessionRevocationReason.EmailChanged, now);

        await transaction.CommitAsync();
    }

    // ── Looking at a link ────────────────────────────────────────────────────

    public const string LinkValid = "valid";
    public const string LinkDone = "done";
    public const string LinkInvalid = "invalid";

    /// <summary>
    /// What the page of an e-mailed link should show, without using the link: "valid" (show
    /// the button or form), "done" (an address-confirming link whose address is already
    /// confirmed: say so, nothing to do) or "invalid" (say the link is no longer valid).
    /// Changes nothing, so mail scanners that open links do no harm. Using the link still
    /// checks everything again.
    /// </summary>
    public async Task<string> LinkStatusAsync(string? token, string? kind)
    {
        var purpose = kind switch
        {
            "verify" => UserTokenPurpose.EmailVerification,
            "activate" => UserTokenPurpose.AccountActivation,
            "reset" => UserTokenPurpose.PasswordReset,
            "emailChange" => UserTokenPurpose.EmailChange,
            _ => null,
        };
        if (purpose == null) return LinkInvalid;

        var row = await tokens.FindAsync(token, purpose);
        if (row == null) return LinkInvalid;

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == row.UserId)
            .Select(u => new { u.Email, u.IsActive, u.EmailVerifiedAt })
            .FirstOrDefaultAsync();
        if (user == null) return LinkInvalid;

        var provesAddress = purpose is UserTokenPurpose.EmailVerification or UserTokenPurpose.AccountActivation;
        var usable = row.UsedAt == null && row.RevokedAt == null && row.ExpiresAt > Now &&
                     (provesAddress ? user.Email == row.Email : user.IsActive);
        if (usable) return LinkValid;

        // Opened again after it was used, or after a newer link was used: the address it was
        // sent to is confirmed, so there is nothing left to do with it.
        if (provesAddress && user.Email == row.Email && user.EmailVerifiedAt != null)
            return LinkDone;

        return LinkInvalid;
    }

    // ── Using links ──────────────────────────────────────────────────────────

    /// <summary>
    /// Records that the owner of the address the link was sent to has proven it. Changes
    /// nothing else: approval and deactivation stay exactly as they are.
    /// </summary>
    /// <returns>
    /// False when this call confirmed the address. True when the link cannot be used any
    /// more but the address it was sent to is already confirmed (the link was opened
    /// again, or a newer link was used): the owner is told so instead of getting an error.
    /// Only the holder of a link sent to that address learns this.
    /// </returns>
    public async Task<bool> VerifyEmailAsync(string? token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockOwnerAsync(token, UserTokenPurpose.EmailVerification);

        var used = await tokens.ConsumeAsync(token, UserTokenPurpose.EmailVerification);
        if (used == null)
        {
            var known = await tokens.FindAsync(token, UserTokenPurpose.EmailVerification) ?? throw InvalidLink();
            var confirmed = await db.Users.AnyAsync(u =>
                u.Id == known.UserId && u.Email == known.Email && u.EmailVerifiedAt != null);
            if (!confirmed) throw InvalidLink();
            return true;
        }

        await MarkVerifiedAsync(used);
        await transaction.CommitAsync();
        return false;
    }

    /// <summary>Proves the address and sets the first password, in one step. Does not sign the user in.</summary>
    public async Task ActivateAsync(string? token, string? newPassword)
    {
        EnsureAcceptablePassword(newPassword);
        var (hash, salt) = await HashAsync(newPassword!);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockOwnerAsync(token, UserTokenPurpose.AccountActivation);

        var used = await tokens.ConsumeAsync(token, UserTokenPurpose.AccountActivation) ?? throw InvalidLink();
        await MarkVerifiedAsync(used);

        var now = Now;
        await db.Users.Where(u => u.Id == used.UserId).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.PasswordHash, hash)
            .SetProperty(x => x.PasswordSalt, salt)
            .SetProperty(x => x.MustChangePassword, false)
            .SetProperty(x => x.LastUpdatedAt, now));
        // The password has just been chosen: a recovery link asked for earlier is not needed any more.
        await tokens.RevokeAllAsync(used.UserId, UserTokenPurpose.PasswordReset);
        await MIO.Infrastructure.Services.SessionRevocation.RevokeAllAsync(db, used.UserId, SessionRevocationReason.PasswordChanged, now);

        await transaction.CommitAsync();
    }

    /// <summary>
    /// Sets a new password from a recovery link and ends every session of the account.
    /// It does not sign the user in, verify anything, approve anything or re-activate anything.
    /// </summary>
    public async Task ResetPasswordAsync(string? token, string? newPassword)
    {
        EnsureAcceptablePassword(newPassword);
        var (hash, salt) = await HashAsync(newPassword!);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockOwnerAsync(token, UserTokenPurpose.PasswordReset);

        var used = await tokens.ConsumeAsync(token, UserTokenPurpose.PasswordReset) ?? throw InvalidLink();

        var now = Now;
        var changed = await db.Users.Where(u => u.Id == used.UserId && u.IsActive).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.PasswordHash, hash)
            .SetProperty(x => x.PasswordSalt, salt)
            .SetProperty(x => x.MustChangePassword, false)
            .SetProperty(x => x.LastUpdatedAt, now));
        if (changed == 0)
            throw InvalidLink();   // deactivated since the link was sent; the transaction rolls back

        await MIO.Infrastructure.Services.SessionRevocation.RevokeAllAsync(db, used.UserId, SessionRevocationReason.PasswordChanged, now);

        await transaction.CommitAsync();
    }

    private async Task LockOwnerAsync(string? token, string purpose)
    {
        var ownerId = await tokens.OwnerOfAsync(token, purpose) ?? throw InvalidLink();
        await AccountTokenService.LockAccountAsync(db, ownerId);
    }

    private async Task MarkVerifiedAsync(UserToken used)
    {
        // The link proves the address it was sent to and no other. If the account's
        // address was changed afterwards, the link proves nothing about the new one.
        var now = Now;
        var matched = await db.Users
            .Where(u => u.Id == used.UserId && u.Email == used.Email)
            .ExecuteUpdateAsync(u => u.SetProperty(
                x => x.EmailVerifiedAt, x => x.EmailVerifiedAt ?? now));
        if (matched == 0)
            throw InvalidLink();
    }

    private static Task<(byte[] Hash, byte[] Salt)> HashAsync(string password) =>
        PasswordHashGate.RunAsync(() =>
        {
            Security.CreatePasswordHash(password, out var hash, out var salt);
            return (hash, salt);
        });
}
