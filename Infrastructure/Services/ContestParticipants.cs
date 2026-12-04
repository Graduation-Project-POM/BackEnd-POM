using Microsoft.EntityFrameworkCore;

namespace MIO.Infrastructure.Services;

// A contest's participants are the distinct students who submitted at least one
// solution (ProblemStudents) in that contest, to a problem that is still part of
// it. Each submission carries its own ContestId, so a problem reused in several
// contests never mixes their participants. Only students in the contest's pool
// count — members of a linked group or enrolled directly via ContestStudents —
// the same pool the leaderboard ranks and that may submit.
// Problem-bank solutions live in ProblemBankSubmissions and never count.
public static class ContestParticipants
{
    public static async Task<Dictionary<int, int>> CountByContestAsync(
        this AppDbContext db, IReadOnlyCollection<int> contestIds)
    {
        if (contestIds.Count == 0)
            return new Dictionary<int, int>();

        return await db.ProblemStudents
            .Where(ps => contestIds.Contains(ps.ContestId) &&
                         ps.Contest.Problems.Any(p => p.ID == ps.ProblemId))
            .Where(ps =>
                db.ContestStudents.Any(cs => cs.ContestId == ps.ContestId && cs.StudentId == ps.StudentId) ||
                db.GroupContests.Any(gc => gc.ContestId == ps.ContestId &&
                                           gc.Group.GroupStudents.Any(gs => gs.StudentId == ps.StudentId)))
            .GroupBy(ps => ps.ContestId)
            // Distinct: several submissions (to different problems) by one
            // student are one participant.
            .Select(g => new { ContestId = g.Key, Count = g.Select(x => x.StudentId).Distinct().Count() })
            .ToDictionaryAsync(x => x.ContestId, x => x.Count);
    }

    public static async Task<int> CountForContestAsync(this AppDbContext db, int contestId)
        => (await db.CountByContestAsync([contestId])).GetValueOrDefault(contestId);
}
