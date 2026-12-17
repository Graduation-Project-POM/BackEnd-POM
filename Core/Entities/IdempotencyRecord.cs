namespace MIO.Core.Entities;

/// <summary>
/// The stored result of one create request that was sent with an <c>Idempotency-Key</c> header.
///
/// A row is written in the same database transaction as the operation itself and only when the
/// operation succeeds, so it exists exactly when the operation was committed. A repeat of the same
/// request (same user, operation and key) is answered with the stored response instead of being
/// executed again. There is never an "in progress" row: an interrupted request leaves nothing behind.
///
/// No foreign key to Users: the rows are short-lived (see <c>Idempotency:RetentionHours</c>) and must
/// not take part in account deletion.
/// </summary>
public class IdempotencyRecord
{
    public long Id { get; set; }

    /// <summary>The authenticated user who sent the request. Keys are only ever matched per user.</summary>
    public int UserId { get; set; }

    /// <summary>The protected operation, e.g. "group.create". Keys are matched per operation.</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>The client's key (16–100 characters, letters, digits, '-' and '_').</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>SHA-256 of the operation and its arguments (route values and body). Never the data itself.</summary>
    public string RequestHash { get; set; } = string.Empty;

    /// <summary>HTTP status of the original successful response.</summary>
    public int StatusCode { get; set; }

    /// <summary>JSON body of the original successful response (replayed as is).</summary>
    public string? ResponseBody { get; set; }

    /// <summary>
    /// .NET type of the original response body, so a replay can be returned as the same object and pass
    /// through the response filters again (e.g. stored image keys become fresh delivery links).
    /// </summary>
    public string? ResponseType { get; set; }

    /// <summary>Location header of the original response (201 Created), if any.</summary>
    public string? Location { get; set; }

    public DateTime CreatedAt { get; set; }
}
