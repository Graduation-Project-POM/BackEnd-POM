using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MIO.Core.Interfaces;
using MIO.Infrastructure;

namespace MIO.API.Idempotency;

/// <summary>
/// Makes a create action safe to retry. Applied with <c>[Idempotent("operation")]</c>.
///
/// A client that does not know whether its request succeeded (the connection dropped before the
/// answer arrived) sends it again with the same <c>Idempotency-Key</c> header. The operation then
/// runs at most once per (user, operation, key); a repeat gets the original response.
///
/// How it stays exactly-once:
/// <list type="bullet">
/// <item>The filter opens the database transaction; the service code joins it (it only starts its
/// own transaction when none is active). The key row is inserted first and completed with the
/// response before the single commit, so the operation and its record are committed together or not
/// at all. An interrupted request (crash, killed connection, exception) leaves nothing behind and a
/// retry simply runs again; there are no "in progress" rows that could go stale.</item>
/// <item>A simultaneous request with the same key blocks on the unique index until the first one
/// commits (then it replays) or rolls back (then it runs). If it waits longer than
/// <c>Idempotency:WaitSeconds</c> it gets 409 REQUEST_IN_PROGRESS and can retry.</item>
/// <item>The key is matched per user and operation, and the request fingerprint (route values and
/// body) must match: the same key with different data gets 422 IDEMPOTENCY_KEY_REUSED.</item>
/// </list>
/// Without the header the action behaves exactly as before. The filter runs after authentication,
/// authorization and model validation, so a replay is only ever given to the same user, still
/// authorised for the endpoint, for a request that passed validation.
/// </summary>
public sealed partial class IdempotencyFilter(
    string operation,
    AppDbContext db,
    ICurrentUserService currentUser,
    TimeProvider time,
    IOptions<JsonOptions> jsonOptions,
    LinkGenerator links,
    IConfiguration configuration,
    ILogger<IdempotencyFilter> logger) : IAsyncActionFilter
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    [GeneratedRegex("^[A-Za-z0-9_-]{16,100}$")]
    private static partial Regex KeyFormat();

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (!request.Headers.TryGetValue(HeaderName, out var values) || values.Count == 0)
        {
            await next(); // no key: unchanged behaviour (backward compatible)
            return;
        }

        var key = values.Count == 1 ? values[0] ?? "" : "";
        var userId = currentUser.UserId;
        if (!KeyFormat().IsMatch(key) || userId <= 0)
        {
            context.Result = Error(StatusCodes.Status400BadRequest, "INVALID_IDEMPOTENCY_KEY",
                "The Idempotency-Key header must be 16 to 100 letters, digits, '-' or '_'.");
            return;
        }

        var json = jsonOptions.Value.JsonSerializerOptions;
        var fingerprint = Fingerprint(context, json);
        var now = time.GetUtcNow().UtcDateTime;
        await PurgeExpiredAsync(now);

        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            await InsertKeyAsync(userId, key, fingerprint, now);
        }
        catch (Exception ex) when (IsUniqueViolation(ex) || IsLockTimeout(ex))
        {
            await RollbackQuietlyAsync(transaction);
            if (IsLockTimeout(ex))
            {
                context.Result = InProgress(context.HttpContext);
                return;
            }

            var existing = await db.IdempotencyRecords.AsNoTracking()
                .FirstOrDefaultAsync(r => r.UserId == userId && r.Operation == operation && r.Key == key);
            if (existing == null)
            {
                // Expired and removed in the meantime: ask the client to try again.
                context.Result = InProgress(context.HttpContext);
                return;
            }
            if (!string.Equals(existing.RequestHash, fingerprint, StringComparison.Ordinal))
            {
                context.Result = Error(StatusCodes.Status422UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED",
                    "This request was already completed with different data.");
                return;
            }

            logger.LogInformation("Replaying {Operation} for user {UserId}", operation, userId);
            context.HttpContext.Response.Headers[ReplayedHeader] = "true";
            if (existing.Location != null) context.HttpContext.Response.Headers.Location = existing.Location;
            context.Result = Replay(existing, json);
            return;
        }

        var executed = await next();
        if (executed.Exception != null && !executed.ExceptionHandled)
        {
            await RollbackQuietlyAsync(transaction); // the exception is handled further up as before
            return;
        }

        var (status, body, location, type) = Describe(executed, json);
        if (status is < 200 or > 299)
        {
            await RollbackQuietlyAsync(transaction); // nothing to remember for a failed request
            return;
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE IdempotencyRecords SET StatusCode = {status}, ResponseBody = {body}, Location = {location}, ResponseType = {type} WHERE UserId = {userId} AND Operation = {operation} AND [Key] = {key}");
        await transaction.CommitAsync(); // operation + its record, atomically
    }

    private async Task InsertKeyAsync(int userId, string key, string fingerprint, DateTime now)
    {
        var waitMs = Math.Clamp(configuration.GetValue("Idempotency:WaitSeconds", 20), 1, 120) * 1000;
        await db.Database.ExecuteSqlRawAsync($"SET LOCK_TIMEOUT {waitMs}");
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IdempotencyRecords (UserId, Operation, [Key], RequestHash, StatusCode, CreatedAt) VALUES ({userId}, {operation}, {key}, {fingerprint}, 0, {now})");
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT -1");
        }
    }

    /// <summary>
    /// Removes rows older than <c>Idempotency:RetentionHours</c> (default 24). Every stored row belongs
    /// to a committed operation, and rows still being written are skipped (READPAST), so clean-up never
    /// touches a request that is running.
    /// </summary>
    private async Task PurgeExpiredAsync(DateTime now)
    {
        var hours = Math.Clamp(configuration.GetValue("Idempotency:RetentionHours", 24), 1, 24 * 30);
        var cutoff = now.AddHours(-hours);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE TOP (200) FROM IdempotencyRecords WITH (READPAST) WHERE CreatedAt < {cutoff}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Idempotency clean-up failed; it is retried on the next request");
        }
    }

    private string Fingerprint(ActionExecutingContext context, JsonSerializerOptions json)
    {
        var arguments = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in context.ActionArguments)
            if (value is not CancellationToken) arguments[name] = value;
        var payload = JsonSerializer.Serialize(new { operation, arguments }, json);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    /// <summary>
    /// The original response again. A named response type is rebuilt as that object so the normal
    /// response filters run on it as they did the first time (stored image keys become fresh, short-lived
    /// links for this caller); anything else is returned as the stored JSON.
    /// </summary>
    private static IActionResult Replay(MIO.Core.Entities.IdempotencyRecord record, JsonSerializerOptions json)
    {
        if (record.ResponseBody != null && record.ResponseType != null)
        {
            var type = Type.GetType(record.ResponseType, throwOnError: false);
            if (type != null && !type.Name.Contains("AnonymousType", StringComparison.Ordinal))
            {
                try
                {
                    var value = JsonSerializer.Deserialize(record.ResponseBody, type, json);
                    if (value != null) return new ObjectResult(value) { StatusCode = record.StatusCode, DeclaredType = type };
                }
                catch (JsonException)
                {
                    // fall back to the stored JSON
                }
            }
        }
        return new ContentResult
        {
            StatusCode = record.StatusCode,
            Content = record.ResponseBody,
            ContentType = "application/json; charset=utf-8",
        };
    }

    private (int Status, string? Body, string? Location, string? Type) Describe(ActionExecutedContext executed, JsonSerializerOptions json)
    {
        switch (executed.Result)
        {
            case ObjectResult result:
                var status = result.StatusCode ?? StatusCodes.Status200OK;
                var body = result.Value == null ? null : JsonSerializer.Serialize(result.Value, result.DeclaredType ?? result.Value.GetType(), json);
                string? location = null;
                if (result is CreatedAtActionResult created)
                    location = links.GetUriByAction(executed.HttpContext, created.ActionName,
                        created.ControllerName ?? executed.RouteData.Values["controller"]?.ToString(), created.RouteValues);
                else if (result is CreatedResult createdAt)
                    location = createdAt.Location;
                return (status, body, location, result.Value?.GetType().AssemblyQualifiedName);
            case IStatusCodeActionResult withStatus:
                return (withStatus.StatusCode ?? StatusCodes.Status200OK, null, null, null);
            default:
                return (StatusCodes.Status200OK, null, null, null);
        }
    }

    /// <summary>
    /// Rolls back; if the connection is already gone (killed, broken), SQL Server has rolled the
    /// transaction back itself, so a failure here is not an error of its own.
    /// </summary>
    private async Task RollbackQuietlyAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try { await transaction.RollbackAsync(); }
        catch (Exception ex) { logger.LogDebug(ex, "Rollback after a failed idempotent request did not complete"); }
    }

    private static bool IsUniqueViolation(Exception ex) => ex.GetBaseException() is SqlException { Number: 2601 or 2627 };
    private static bool IsLockTimeout(Exception ex) => ex.GetBaseException() is SqlException { Number: 1222 };

    private static ObjectResult InProgress(HttpContext http)
    {
        http.Response.Headers["Retry-After"] = "2";
        return Error(StatusCodes.Status409Conflict, "REQUEST_IN_PROGRESS",
            "The same request is still being processed. Please try again in a moment.");
    }

    private static ObjectResult Error(int status, string code, string message) =>
        new(new { status, code, message }) { StatusCode = status };
}

/// <summary>Marks a create action as safe to retry with an <c>Idempotency-Key</c> header.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IdempotentAttribute : TypeFilterAttribute
{
    public IdempotentAttribute(string operation) : base(typeof(IdempotencyFilter))
    {
        Arguments = [operation];
    }
}
