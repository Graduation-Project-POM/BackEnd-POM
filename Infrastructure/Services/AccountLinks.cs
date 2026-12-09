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
        var token = NewToken();
        await IssueRowAsync(user, purpose, forEmail, Hash(token));
        return token;
    }

    /// <summary>
    /// Like <see cref="IssueAsync"/>, but no usable token exists yet: the row holds the hash of a
    /// random value nobody knows. The e-mail outbox creates the real token when it delivers the
    /// link (and replaces the hash), so no token is ever stored waiting for delivery. The row's
    /// expiry counts from now, however late the e-mail goes out.
    /// </summary>
    public Task<UserToken> IssueForDeliveryAsync(User user, string purpose, string? forEmail = null) =>
        IssueRowAsync(user, purpose, forEmail, Hash(NewToken()));

    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<UserToken> IssueRowAsync(User user, string purpose, string? forEmail, string tokenHash)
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

        var row = new UserToken
        {
            UserId = user.Id,
            Purpose = purpose,
            TokenHash = tokenHash,
            Email = forEmail ?? user.Email,
            CreatedAt = now,
            ExpiresAt = now + settings.LifetimeOf(purpose),
        };
        db.UserTokens.Add(row);
        await db.SaveChangesAsync();
        return row;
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
/// A rendered account e-mail: subject, HTML body and the plain-text alternative. Deconstructs to
/// (Subject, Body) as before.
/// </summary>
public sealed record EmailContent(string Subject, string Body, string Text)
{
    public void Deconstruct(out string subject, out string body)
    {
        subject = Subject;
        body = Body;
    }

    public static implicit operator (string Subject, string Body)(EmailContent content) => (content.Subject, content.Body);

    public OutgoingEmail ToOutgoing(string to, string kind) => new(to, Subject, Body, Text, kind);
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
    // Below the button the same address is written out as plain text (owner decision
    // 2026-12-09, e-mail infrastructure: fallback text link) for clients where the button does
    // not work; it is not a second link. The subject starts with the Arabic text and keeps the
    // English text unchanged after it. Every message also has a plain-text alternative.

    public static EmailContent Verification(string firstName, string link, TimeSpan validFor) => Message(
        "تأكيد بريدك الإلكتروني", "Confirm your e-mail address", firstName,
        ar: [Text("يرجى تأكيد أن عنوان البريد الإلكتروني هذا يخصّك، باستخدام الزر أدناه."),
             ValidityAr(validFor),
             Text("يراجع أحد المسؤولين طلب تسجيلك بعد أن تؤكد عنوانك."),
             Text("إذا لم تُنشئ حسابًا لدينا، فتجاهل هذه الرسالة؛ لن يحدث شيء.")],
        en: [Text("Please confirm that this e-mail address belongs to you, using the button below."),
             ValidityEn(validFor),
             Text("Your registration is reviewed by an administrator after you have confirmed the address."),
             Text("If you did not create an account with us, ignore this message; nothing will happen.")],
        action: (link, "تأكيد البريد الإلكتروني", "Confirm e-mail address"));

    /// <summary>
    /// The account's generated user name is included: sign-in accepts only the user name, and an
    /// account created by an administrator has no other way to learn it. No password is ever sent.
    /// </summary>
    public static EmailContent Activation(string firstName, string userName, string link, TimeSpan validFor) => Message(
        "تفعيل حسابك", "Activate your account", firstName,
        ar: [Text("أُنشئ لك حساب. استخدم الزر أدناه لتأكيد عنوان بريدك الإلكتروني واختيار كلمة المرور."),
             UserNameBlock("اسم المستخدم الخاص بك", userName,
                 "ستحتاج إلى اسم المستخدم هذا مع كلمة المرور التي تختارها لتسجيل الدخول، فاحتفظ به."),
             ValidityAr(validFor),
             Text("إذا لم تكن تتوقع هذه الرسالة، فتجاهلها أو تواصل مع أحد المسؤولين.")],
        en: [Text("An account has been created for you. Use the button below to confirm your e-mail address and choose your password."),
             UserNameBlock("Your user name", userName,
                 "You need this user name, together with the password you choose, to sign in. Please keep it."),
             ValidityEn(validFor),
             Text("If you were not expecting this message, ignore it or contact an administrator.")],
        action: (link, "تفعيل الحساب", "Activate account"));

    public static EmailContent PasswordReset(string firstName, string link, TimeSpan validFor) => Message(
        "إعادة تعيين كلمة المرور", "Reset your password", firstName,
        ar: [Text("تلقّينا طلبًا لإعادة تعيين كلمة مرور حسابك. استخدم الزر أدناه لاختيار كلمة مرور جديدة."),
             ValidityAr(validFor),
             Text("إذا لم تطلب ذلك فيمكنك تجاهل هذه الرسالة؛ ستبقى كلمة مرورك كما هي.")],
        en: [Text("We received a request to reset the password of your account. Use the button below to choose a new password."),
             ValidityEn(validFor),
             Text("If you did not ask for this, you can ignore this message; your password stays as it is.")],
        action: (link, "اختيار كلمة مرور جديدة", "Choose a new password"));

    public static EmailContent EmailChangeConfirmation(string firstName, string link, TimeSpan validFor) => Message(
        "تأكيد عنوان بريدك الإلكتروني الجديد", "Confirm your new e-mail address", firstName,
        ar: [Text("طلبتَ استخدام عنوان البريد الإلكتروني هذا لحسابك. يرجى تأكيد أنه يخصّك باستخدام الزر أدناه."),
             ValidityAr(validFor),
             Text("يبقى عنوانك الحالي مستخدمًا حتى تؤكد. بعد التأكيد سيُسجَّل خروجك من جميع الأجهزة وتسجّل الدخول من جديد."),
             Text("إذا لم تطلب هذا التغيير، فتجاهل هذه الرسالة؛ لن يتغيّر شيء.")],
        en: [Text("You asked to use this e-mail address for your account. Please confirm that it belongs to you, using the button below."),
             ValidityEn(validFor),
             Text("Your current address stays in use until you confirm. After confirming you will be signed out on all devices and sign in again."),
             Text("If you did not ask for this change, ignore this message; nothing will change.")],
        action: (link, "تأكيد العنوان الجديد", "Confirm new e-mail address"));

    /// <summary>Sent to the address the account has now, so its owner hears about a change they did not ask for.</summary>
    public static EmailContent EmailChangeRequested(string firstName, string newEmail) => Message(
        "طُلب تغيير عنوان بريدك الإلكتروني", "A change of your e-mail address was requested", firstName,
        ar: [new($"<p style=\"{P}\">طُلب تغيير عنوان البريد الإلكتروني لحسابك إلى {Ltr(newEmail, bold: true)}.</p>",
                 $"طُلب تغيير عنوان البريد الإلكتروني لحسابك إلى {newEmail}."),
             Text("لم يتغيّر شيء بعد. يحدث التغيير فقط إذا فُتح الرابط المرسل إلى العنوان الجديد."),
             Text("إذا لم تكن أنت، فغيّر كلمة مرورك الآن وتواصل مع أحد المسؤولين.")],
        en: [new($"<p style=\"{P}\">A request was made to change the e-mail address of your account to {Ltr(newEmail, bold: true)}.</p>",
                 $"A request was made to change the e-mail address of your account to {newEmail}."),
             Text("Nothing has changed yet. The change happens only if the link sent to that new address is opened."),
             Text("If this was not you, change your password now and contact an administrator.")],
        action: null);

    public static EmailContent RegistrationAttempt(string firstName, string frontendBaseUrl) => Message(
        "محاولة تسجيل ببياناتك", "Registration attempt with your details", firstName,
        ar: [Text("حاول شخص ما إنشاء حساب جديد باستخدام عنوان بريد إلكتروني أو رقم هاتف مسجَّل لحسابك."),
             Text("إذا كنت أنت: لديك حساب بالفعل. يمكنك تسجيل الدخول باستخدام الزر أدناه، أو استخدام «نسيت كلمة المرور» في صفحة تسجيل الدخول."),
             Text("إذا لم تكن أنت، فلا داعي لأي إجراء. لم يتغيّر حسابك.")],
        en: [Text("Someone tried to create a new account using an e-mail address or phone number that is already registered to your account."),
             Text("If this was you: you already have an account. You can sign in using the button below, or use \"Forgot password\" on the sign-in page."),
             Text("If this was not you, you do not need to do anything. Your account has not been changed.")],
        action: (frontendBaseUrl, "تسجيل الدخول", "Sign in"));

    /// <summary>A registration was accepted by an administrator.</summary>
    public static EmailContent Accepted(string firstName) => Message(
        "تم قبولك في PMO", "Accepted in PMO", firstName,
        ar: [new($"<p style=\"{P}\">يسعدنا إبلاغك بقبولك في برنامج التدريب الخاص بـ<strong>الأولمبياد الفلسطيني للرياضيات</strong>.</p>",
                 "يسعدنا إبلاغك بقبولك في برنامج التدريب الخاص بالأولمبياد الفلسطيني للرياضيات.")],
        en: [new($"<p style=\"{P}\">We are pleased to inform you that you have been accepted into the training program for the <strong>Palestinian Mathematics Olympiad</strong>.</p>",
                 "We are pleased to inform you that you have been accepted into the training program for the Palestinian Mathematics Olympiad.")],
        action: null);

    // ── Layout ──────────────────────────────────────────────────────────────
    // Plain HTML with inline styles and layout tables, so it renders in common mail clients;
    // no images, tracking or external resources (nothing is fetched when the message is opened).

    /// <summary>One paragraph (or block) in both forms: HTML and plain text.</summary>
    private sealed record Part(string Html, string Plain);

    private const string BrandColor = "#7A1E1E";
    private const string ArabicFont = "Tahoma, 'Segoe UI', Arial, sans-serif";
    private const string LatinFont = "'Segoe UI', Helvetica, Arial, sans-serif";
    private const string P = "margin:0 0 14px 0;font-size:15px;line-height:1.7;color:#2d2d2d;";
    private const string Small = "margin:0 0 6px 0;font-size:12px;line-height:1.6;color:#6b6b6b;";

    private const string SecurityAr = "لن يطلب منك فريق PMO كلمة مرورك أبدًا عبر البريد الإلكتروني.";
    private const string SecurityEn = "The PMO team will never ask for your password by e-mail.";
    private const string FallbackAr = "إذا لم يعمل الزر، فانسخ الرابط التالي والصقه في متصفحك:";
    private const string FallbackEn = "If the button does not work, copy and paste this address into your browser:";

    private static Part Text(string text) => new($"<p style=\"{P}\">{WebUtility.HtmlEncode(text)}</p>", text);

    /// <summary>Text from a person inside a right-to-left paragraph: isolated, left to right.</summary>
    private static string Ltr(string text, bool bold = false)
    {
        var inner = $"<span dir=\"ltr\" style=\"unicode-bidi:isolate;\">{WebUtility.HtmlEncode(text)}</span>";
        return bold ? $"<strong>{inner}</strong>" : inner;
    }

    private static Part UserNameBlock(string label, string userName, string explanation) => new($"""
        <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="margin:0 0 14px 0;">
          <tr><td style="background:#f8f1f1;border-radius:6px;padding:12px 16px;">
            <p style="margin:0 0 6px 0;font-size:13px;color:#6b6b6b;">{WebUtility.HtmlEncode(label)}</p>
            <p style="margin:0 0 8px 0;font-size:18px;font-weight:bold;color:{BrandColor};">{Ltr(userName)}</p>
            <p style="margin:0;font-size:14px;line-height:1.6;color:#2d2d2d;">{WebUtility.HtmlEncode(explanation)}</p>
          </td></tr>
        </table>
        """, $"{label}: {userName}\n{explanation}");

    private static Part ValidityAr(TimeSpan validFor) => Text(validFor.TotalHours >= 1
        ? $"يمكن استخدام الرابط مرة واحدة، وهو صالح لمدة {validFor.TotalHours:0} ساعة."
        : $"يمكن استخدام الرابط مرة واحدة، وهو صالح لمدة {validFor.TotalMinutes:0} دقيقة.");

    private static Part ValidityEn(TimeSpan validFor) => Text(validFor.TotalHours >= 1
        ? $"The link can be used once and is valid for {validFor.TotalHours:0} hours."
        : $"The link can be used once and is valid for {validFor.TotalMinutes:0} minutes.");

    private static EmailContent Message(
        string subjectAr, string subjectEn, string firstName,
        Part[] ar, Part[] en, (string Href, string LabelAr, string LabelEn)? action)
    {
        var name = WebUtility.HtmlEncode(firstName);
        var button = action is { } a ? $"""
                  <tr><td align="center" style="padding:4px 28px 18px 28px;">
                    <a href="{WebUtility.HtmlEncode(a.Href)}" style="display:inline-block;background:{BrandColor};color:#ffffff;text-decoration:none;font-weight:bold;font-size:15px;line-height:1.4;padding:12px 28px;border-radius:6px;">
                      <span dir="rtl" lang="ar" style="font-family:{ArabicFont};">{WebUtility.HtmlEncode(a.LabelAr)}</span>
                      &nbsp;·&nbsp;
                      <span dir="ltr" lang="en" style="font-family:{LatinFont};">{WebUtility.HtmlEncode(a.LabelEn)}</span>
                    </a>
                  </td></tr>
                  <tr><td style="padding:0 28px 24px 28px;">
                    <p dir="rtl" lang="ar" style="{Small}text-align:right;font-family:{ArabicFont};">{WebUtility.HtmlEncode(FallbackAr)}</p>
                    <p dir="ltr" lang="en" style="{Small}text-align:left;font-family:{LatinFont};">{WebUtility.HtmlEncode(FallbackEn)}</p>
                    <p dir="ltr" style="margin:6px 0 0 0;font-family:Consolas,'Courier New',monospace;font-size:12px;line-height:1.5;color:#2d2d2d;word-break:break-all;overflow-wrap:anywhere;text-align:left;background:#f6f6f6;border-radius:4px;padding:8px 10px;">{WebUtility.HtmlEncode(a.Href)}</p>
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
                      {string.Join("\n", ar.Select(p => p.Html))}
                      <p style="{P}">مع أطيب التحيات،<br>فريق الأولمبياد الفلسطيني للرياضيات</p>
                    </td></tr>
                    <tr><td style="padding:0 28px;"><div style="border-top:1px solid #eeeeee;height:1px;line-height:1px;font-size:1px;">&nbsp;</div></td></tr>
                    <tr><td dir="ltr" lang="en" align="left" style="padding:20px 28px 8px 28px;text-align:left;font-family:{LatinFont};">
                      <p style="{P}">Dear <strong>{name}</strong>,</p>
                      {string.Join("\n", en.Select(p => p.Html))}
                      <p style="{P}">Best regards,<br>The Palestinian Mathematics Olympiad Team</p>
                    </td></tr>
            {button}
                  </table>
                  <p dir="rtl" lang="ar" style="margin:14px 0 0 0;font-family:{ArabicFont};font-size:12px;color:#8a8a8a;">{WebUtility.HtmlEncode(SecurityAr)}</p>
                  <p dir="ltr" lang="en" style="margin:4px 0 0 0;font-family:{LatinFont};font-size:12px;color:#8a8a8a;">{WebUtility.HtmlEncode(SecurityEn)}</p>
                  <p style="margin:8px 0 0 0;font-family:{LatinFont};font-size:12px;color:#8a8a8a;">PMO · Palestinian Mathematics Olympiad</p>
                </td></tr>
              </table>
            </body>
            </html>
            """;

        var text = new System.Text.StringBuilder();
        text.AppendLine($"مرحبًا {firstName}،").AppendLine();
        foreach (var part in ar) text.AppendLine(part.Plain).AppendLine();
        text.AppendLine("مع أطيب التحيات،").AppendLine("فريق الأولمبياد الفلسطيني للرياضيات").AppendLine();
        text.AppendLine("------------------------------").AppendLine();
        text.AppendLine($"Dear {firstName},").AppendLine();
        foreach (var part in en) text.AppendLine(part.Plain).AppendLine();
        text.AppendLine("Best regards,").AppendLine("The Palestinian Mathematics Olympiad Team").AppendLine();
        if (action is { } link)
        {
            text.AppendLine("------------------------------");
            text.AppendLine($"{link.LabelAr} / {link.LabelEn}:");
            text.AppendLine(link.Href).AppendLine();
        }
        text.AppendLine("------------------------------");
        text.AppendLine(SecurityAr).AppendLine(SecurityEn);
        text.AppendLine("PMO · Palestinian Mathematics Olympiad");

        return new EmailContent($"{subjectAr} | {subjectEn} — Palestinian Mathematics Olympiad", body, text.ToString().Replace("\r\n", "\n"));
    }
}

/// <summary>
/// E-mail verification, account activation with password setup, and password recovery.
/// Anonymous callers always get the same answer whether or not an account exists.
/// </summary>
public sealed class AccountLinkService(
    AppDbContext db, TimeProvider time, AccountTokenService tokens, AccountLinkSettings settings,
    EmailOutbox outbox, EmailOutboxSignal signal, AccountThrottle throttle)
{
    public const string InvalidTokenCode = "INVALID_OR_EXPIRED_LINK";

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Runs the work (token rows and outbox messages) in one transaction, so a message exists
    /// exactly when the change it reports was saved; joins the caller's transaction if there is
    /// one. The dispatcher is woken afterwards (it keeps looking briefly if an outer transaction
    /// commits later).
    /// </summary>
    private async Task InTransactionAsync(Func<Task> work)
    {
        if (db.Database.CurrentTransaction != null)
        {
            await work();
            await db.SaveChangesAsync();
        }
        else
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await work();
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        signal.Notify();
    }

    /// <summary>A link e-mail: its token row now (no usable token yet), the message in the outbox.</summary>
    private Task QueueLinkAsync(User user, string purpose, string kind) =>
        InTransactionAsync(async () =>
        {
            var row = await tokens.IssueForDeliveryAsync(user, purpose);
            outbox.Add(kind, user.Email, user.Id, row.Id, row.ExpiresAt);
        });

    private static AppException InvalidLink() =>
        new(InvalidTokenCode, "This link is not valid any more. Please request a new one.", StatusCodes.Status400BadRequest);

    public static void EnsureAcceptablePassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8 || password.Length > 256)
            throw new AppException("WEAK_PASSWORD", "The password must be at least 8 characters long", StatusCodes.Status400BadRequest);
    }

    // ── Sending links ────────────────────────────────────────────────────────

    public Task SendVerificationAsync(User user) =>
        QueueLinkAsync(user, UserTokenPurpose.EmailVerification, EmailOutboxKind.Verification);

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
            .Select(u => new { u.Email })
            .FirstOrDefaultAsync();
        if (owner == null) return;

        await InTransactionAsync(() =>
        {
            outbox.Add(EmailOutboxKind.RegistrationAttempt, owner.Email, ownerUserId);
            return Task.CompletedTask;
        });
    }

    public Task SendActivationAsync(User user) =>
        QueueLinkAsync(user, UserTokenPurpose.AccountActivation, EmailOutboxKind.Activation);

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

        await QueueLinkAsync(user, UserTokenPurpose.PasswordReset, EmailOutboxKind.PasswordReset);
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

        // Both messages in one transaction with the token: the link to the new address and the
        // notice to the address the account has now.
        await InTransactionAsync(async () =>
        {
            var row = await tokens.IssueForDeliveryAsync(user, UserTokenPurpose.EmailChange, forEmail: address);
            outbox.Add(EmailOutboxKind.EmailChange, address, user.Id, row.Id, row.ExpiresAt);
            outbox.Add(EmailOutboxKind.EmailChangeNotice, user.Email, user.Id,
                parameters: new Dictionary<string, string> { ["newEmail"] = address });
        });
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

    // ── Using links ──────────────────────────────────────────────────────────

    /// <summary>
    /// Records that the owner of the address the link was sent to has proven it. Changes
    /// nothing else: approval and deactivation stay exactly as they are.
    /// </summary>
    public async Task VerifyEmailAsync(string? token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await LockOwnerAsync(token, UserTokenPurpose.EmailVerification);

        var used = await tokens.ConsumeAsync(token, UserTokenPurpose.EmailVerification) ?? throw InvalidLink();
        await MarkVerifiedAsync(used);

        await transaction.CommitAsync();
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
