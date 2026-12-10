using Microsoft.EntityFrameworkCore;

namespace MIO.Infrastructure.Services;

// A contest's participants are the distinct students who have submitted at least one
// solution in that contest (ProblemStudents). Each submission carries its own ContestId,
// so a problem reused in several contests never mixes their participants.
// Membership of the contest's group alone does not make a participant, a legacy
// direct-enrollment row does not either, and a student who is later removed from the
// group or deactivated stays a participant. Several submissions count once.
// Problem-bank solutions live in ProblemBankSubmissions and never count.
public static class ContestParticipants
{
    public static async Task<Dictionary<int, int>> CountByContestAsync(
        this AppDbContext db, IReadOnlyCollection<int> contestIds)
    {
        if (contestIds.Count == 0)
            return new Dictionary<int, int>();

        return await db.ProblemStudents
            .Where(ps => contestIds.Contains(ps.ContestId))
            .GroupBy(ps => ps.ContestId)
            .Select(g => new { ContestId = g.Key, Count = g.Select(x => x.StudentId).Distinct().Count() })
            .ToDictionaryAsync(x => x.ContestId, x => x.Count);
    }

    public static async Task<int> CountForContestAsync(this AppDbContext db, int contestId)
        => (await db.CountByContestAsync([contestId])).GetValueOrDefault(contestId);
}
