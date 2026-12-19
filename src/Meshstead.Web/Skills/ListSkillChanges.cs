using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Skills;

/// <summary>
/// What the caller may read of an agent's recent skill changes (the 30-day digest), the start of the days they asked to see (all read
/// at one instant), and when they last read the agent's changes (null: never).
/// </summary>
public sealed record RecentSkillChanges(SkillDigest Digest, DateTimeOffset Since, DateTimeOffset? SeenAt);

public static class ListSkillChangesEndpoint
{
    /// <summary>The days Recent changes shows when the request does not say.</summary>
    public const int DefaultDays = 7;

    /// <summary>
    /// The gate, then the reads (A-frame: the method below only maps). The agent is Wolverine's optional load of the route's id
    /// (<c>[Entity(Required = false)]</c>): one that does not exist and one of another org are the same 404 problem with the fixed RFC
    /// body, and nothing else is read. Otherwise, as of one reading of the clock: what the caller may read of the agent's last
    /// <see cref="SkillStore.DigestDays"/> days of changes (<see cref="SkillStore.DigestForViewerAsync(IQuerySession, IConversationReader, AgentId, Person, DateTimeOffset, CancellationToken)"/>),
    /// the start of the <paramref name="days"/> they asked to see (1 to <see cref="SkillStore.DigestDays"/>; default
    /// <see cref="DefaultDays"/>), when they last read them, and the org's names. The caller is the caller middleware's.
    /// </summary>
    public static async Task<(ProblemDetails, RecentSkillChanges?, AuthorNames?)> LoadAsync([Entity("agentId", Required = false)] AgentDefinition? agent,
        [NotBody] Person caller, IQuerySession session, IConversationReader reader, TimeProvider clock, CancellationToken ct, int days = DefaultDays)
    {
        if (agent is null || agent.OrgId != caller.OrgId || (agent.OwnerPersonId is { } owner && owner != caller.Id)) return (Refusals.NotFound(), null, null);
        var now = clock.GetUtcNow();
        var digest = await SkillStore.DigestForViewerAsync(session, reader, new AgentId(agent.Id), caller, now, ct);
        var seen = await session.LoadAsync<SkillDigestRead>(SkillDigestRead.IdFor(caller.Id, agent.Id), ct);
        var since = now - TimeSpan.FromDays(Math.Clamp(days, 1, SkillStore.DigestDays));
        return (WolverineContinue.NoProblems, new RecentSkillChanges(digest, since, seen?.SeenAt), await AuthorNames.LoadAsync(session, caller.OrgId, ct));
    }

    /// <summary>
    /// The changes of the days asked for, newest first; the skills ready to share and those that stay; and how much is unread, whatever
    /// the days.
    /// </summary>
    // A read: the optional [Entity] load of the agent would otherwise make the chain transactional (AutoApplyTransactions treats it as a
    // persistence dependency), so it would commit its session and flush the outbox (skill wolverine-http-fundamentals, "QUERY and
    // transactional middleware": a read made transactional is "a footgun to avoid").
    [NonTransactional]
    [WolverineGet("/api/agents/{agentId}/skills/changes")]
    public static SkillChangesView Get([NotBody] RecentSkillChanges recent, [NotBody] AuthorNames names, [NotBody] Person caller) =>
        SkillViews.Changes(recent.Digest, recent.SeenAt, names, caller, recent.Since);
}
