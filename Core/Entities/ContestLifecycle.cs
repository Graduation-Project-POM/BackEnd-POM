using MIO.Core.Enums;

namespace MIO2.Core.Entities;

public static class ContestLifecycle
{
    public static bool IsCancelled(ContestStatus storedStatus) => storedStatus == ContestStatus.Cancelled;

    public static bool HasStarted(DateTime startAt, DateTime nowUtc) => nowUtc >= startAt;

    public static bool HasEnded(DateTime endAt, DateTime nowUtc) => nowUtc >= endAt;

    public static bool IsWithinWindow(DateTime startAt, DateTime endAt, DateTime nowUtc) =>
        HasStarted(startAt, nowUtc) && !HasEnded(endAt, nowUtc);

    public static ContestStatus GetStatus(ContestStatus storedStatus, DateTime startAt, DateTime endAt, DateTime nowUtc)
    {
        if (IsCancelled(storedStatus)) return ContestStatus.Cancelled;
        if (!HasStarted(startAt, nowUtc)) return ContestStatus.Upcoming;
        return HasEnded(endAt, nowUtc) ? ContestStatus.Ended : ContestStatus.Running;
    }

    public static ContestStatus GetStatus(Contest contest, DateTime nowUtc) =>
        GetStatus(contest.Status, contest.StartAt, contest.EndAt, nowUtc);

    public static bool WasCancelledAfterStart(ContestStatus storedStatus, DateTime startAt, DateTime? cancelledAt) =>
        IsCancelled(storedStatus) && cancelledAt.HasValue && cancelledAt.Value >= startAt;

    public static bool StatementsVisibleToStudents(
        ContestStatus storedStatus, DateTime startAt, DateTime? cancelledAt, DateTime nowUtc)
    {
        if (!HasStarted(startAt, nowUtc)) return false;
        if (!IsCancelled(storedStatus)) return true;
        return WasCancelledAfterStart(storedStatus, startAt, cancelledAt);
    }
}
