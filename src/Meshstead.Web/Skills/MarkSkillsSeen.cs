using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Skills;

/// <summary>The caller has read an agent's recent skill changes as far as <paramref name="Through"/> (the newest it was given).</summary>
public sealed record MarkSkillsSeen(DateTimeOffset Through);

public static class MarkSkillsSeenEndpoint
{
    /// <summary>
    /// The agent, or the one fixed 404 for an id of nothing and of another org's agent; and the caller's own mark, if any. The caller is
    /// the caller middleware's (<c>[NotBody] Person caller</c>): nobody marks for another.
    /// </summary>
    public static async Task<(ProblemDetails, SkillDigestRead?)> LoadAsync(string agentId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        if (await session.LoadAsync<AgentDefinition>(agentId, ct) is not { } agent || agent.OrgId != caller.OrgId) return (Refusals.NotFound(), null);
        var id = SkillDigestRead.IdFor(caller.Id, agent.Id);
        return (WolverineContinue.NoProblems, await session.LoadAsync<SkillDigestRead>(id, ct)
            ?? new SkillDigestRead { Id = id, PersonId = caller.Id, Agent = agent.Id });
    }

    /// <summary>Never later than now, nor earlier than it was: what changed since the page was read stays unread. 204.</summary>
    [WolverinePost("/api/agents/{agentId}/skills/seen"), EmptyResponse]
    public static Store<SkillDigestRead> Post(MarkSkillsSeen cmd, [NotBody] SkillDigestRead read, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var through = cmd.Through < now ? cmd.Through.ToUniversalTime() : now;
        if (through > read.SeenAt) read.SeenAt = through;
        return Storage.Store(read);
    }
}
