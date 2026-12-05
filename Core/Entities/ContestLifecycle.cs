using MIO.Core.Enums;

namespace MIO2.Core.Entities;

/// <summary>
/// The single definition of a contest's state and time boundaries.
///
/// All times are UTC. The start is inclusive and the end is exclusive:
///   Upcoming   now &lt; StartAt
///   Running    StartAt &lt;= now &lt; EndAt
///   Ended      now &gt;= EndAt
/// Cancelled overrides the dates, is terminal, and is the only value of the stored
/// Status column that carries meaning; the other values are derived, never trusted.
/// </summary>
public static class ContestLifecycle
{
    public static bool IsCancelled(ContestStatus storedStatus) => storedStatus == ContestStatus.Cancelled;

    public static bool HasStarted(DateTime startAt, DateTime nowUtc) => nowUtc >= startAt;

    public static bool HasEnded(DateTime endAt, DateTime nowUtc) => nowUtc >= endAt;

    public static bool IsWithinWindow(DateTime startAt, DateTime endAt, DateTime nowUtc) =>
        HasStarted(startAt, nowUtc) && !HasEnded(endAt, nowUtc);

    /// <summary>The state to show and to act on.</summary>
    public static ContestStatus GetStatus(ContestStatus storedStatus, DateTime startAt, DateTime endAt, DateTime nowUtc)
    {
        if (IsCancelled(storedStatus)) return ContestStatus.Cancelled;
        if (!HasStarted(startAt, nowUtc)) return ContestStatus.Upcoming;
        return HasEnded(endAt, nowUtc) ? ContestStatus.Ended : ContestStatus.Running;
    }

    public static ContestStatus GetStatus(Contest contest, DateTime nowUtc) =>
        GetStatus(contest.Status, contest.StartAt, contest.EndAt, nowUtc);

    /// <summary>
    /// True when the contest was cancelled after it had started. A cancelled contest with
    /// no recorded cancellation time (data from before the timestamp existed) is NOT
    /// treated as started: the conservative reading applies until it is classified.
    /// </summary>
    public static bool WasCancelledAfterStart(ContestStatus storedStatus, DateTime startAt, DateTime? cancelledAt) =>
        IsCancelled(storedStatus) && cancelledAt.HasValue && cancelledAt.Value >= startAt;

    /// <summary>
    /// Whether students who are entitled to the contest may read its problem statements:
    /// from the start time onwards, and afterwards for review — except when the contest was
    /// cancelled before it started, in which case they are never shown.
    /// </summary>
    public static bool StatementsVisibleToStudents(
        ContestStatus storedStatus, DateTime startAt, DateTime? cancelledAt, DateTime nowUtc)
    {
        if (!HasStarted(startAt, nowUtc)) return false;
        if (!IsCancelled(storedStatus)) return true;
        return WasCancelledAfterStart(storedStatus, startAt, cancelledAt);
    }
}
