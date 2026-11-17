using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class ListSkillChangesEndpoint
{
    /// <summary>The days Recent changes shows when the request does not say.</summary>
    public const int DefaultDays = 7;

    /// <summary>
    /// The gate, then the reads (A-frame: the method below only maps and filters). An agent that is not one of the caller's org is a 404
    /// problem with the fixed RFC body, read nothing past the agent (<see cref="SkillAgentGate"/>). Otherwise what the caller may read of
    /// the agent's last <see cref="SkillStore.DigestDays"/> days of changes (<see cref="SkillStore.DigestForViewerAsync"/>), when they last
    /// read them (none, never), and the org's names. The caller is the caller middleware's.
    /// </summary>
    public static async Task<(ProblemDetails, SkillDigest?, SkillDigestRead?, AuthorNames?)> LoadAsync(string agentId, [NotBody] Person caller,
        IQuerySession session, IConversationReader reader, TimeProvider clock, CancellationToken ct)
    {
        if (await SkillAgentGate.OfCallersOrgAsync(session, agentId, caller, ct) is not { } agent) return (Refusals.NotFound(), null, null, null);
        var digest = await SkillStore.DigestForViewerAsync(session, reader, agent, caller, clock.GetUtcNow(), ct);
        var seen = await session.LoadAsync<SkillDigestRead>(SkillDigestRead.IdFor(caller.Id, agent.Value), ct);
        return (WolverineContinue.NoProblems, digest, seen, await AuthorNames.LoadAsync(session, caller.OrgId, ct));
    }

    /// <summary>
    /// The changes of the last <paramref name="days"/> days (1 to <see cref="SkillStore.DigestDays"/>; default
    /// <see cref="DefaultDays"/>), newest first; the skills ready to share and those that stay; and how much is unread, whatever the days.
    /// </summary>
    [WolverineGet("/api/agents/{agentId}/skills/changes")]
    public static SkillChangesView Get([NotBody] SkillDigest digest, [NotBody] SkillDigestRead? seen, [NotBody] AuthorNames names,
        [NotBody] Person caller, TimeProvider clock, int days = DefaultDays) =>
        SkillViews.Changes(digest, seen?.SeenAt, names, caller, clock.GetUtcNow(), Math.Clamp(days, 1, SkillStore.DigestDays));
}
