using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>One agent of the caller's org, what the caller may read of its recent skill changes, and when they last read them (null: never).</summary>
public sealed record AgentDigest(AgentDefinition Agent, SkillDigest Digest, DateTimeOffset? SeenAt);

public static class SkillsUnreadEndpoint
{
    /// <summary>
    /// The reads (A-frame: the method below only counts): every agent of the caller's org, by id, what the caller may read of each one's
    /// recent changes (<see cref="SkillStore.DigestForViewerAsync"/>, the same digest Recent changes counts), and when they last read
    /// each. No gate: every person of the org has a count, of what they may see. The caller is the caller middleware's.
    /// </summary>
    public static async Task<IReadOnlyList<AgentDigest>> LoadAsync([NotBody] Person caller, IQuerySession session, IConversationReader reader,
        TimeProvider clock, CancellationToken ct)
    {
        var orgId = caller.OrgId;
        var agents = (await session.Query<AgentDefinition>().Where(a => a.OrgId == orgId).ToListAsync(ct))
            .OrderBy(a => a.Id, StringComparer.Ordinal)
            .ToList();
        if (agents.Count == 0) return [];
        var seen = (await session.LoadManyAsync<SkillDigestRead>(ct, agents.Select(a => SkillDigestRead.IdFor(caller.Id, a.Id))))
            .Where(r => r.PersonId == caller.Id)
            .ToDictionary(r => r.Agent, StringComparer.Ordinal);
        var now = clock.GetUtcNow();
        var digests = new List<AgentDigest>(agents.Count);
        foreach (var agent in agents)
            if (AgentId.TryParse(agent.Id, out var id))
                digests.Add(new AgentDigest(agent, await SkillStore.DigestForViewerAsync(session, reader, id, caller, now, ct),
                    seen.TryGetValue(agent.Id, out var read) ? read.SeenAt : null));
        return digests;
    }

    /// <summary>For every agent of the caller's org, how much of its recent skill changes the caller has not read (0 when nothing).</summary>
    [WolverineGet("/api/skills/unread")]
    public static IReadOnlyList<SkillUnread> Get([NotBody] IReadOnlyList<AgentDigest> digests) =>
        [.. digests.Select(d => new SkillUnread(d.Agent.Id, d.Agent.DisplayName, d.Digest.Unread(d.SeenAt)))];
}
