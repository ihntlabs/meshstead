using Marten;
using Marten.Patching;
using Meshstead.Agents;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Skills;

/// <summary>The caller has read an agent's recent skill changes as far as <paramref name="Through"/> (the newest it was given).</summary>
public sealed record MarkSkillsSeen(DateTimeOffset Through);

public static class MarkSkillsSeenEndpoint
{
    /// <summary>
    /// The agent, or the one fixed 404 for an id of nothing and of another org's agent; and whether the caller has a mark yet. The caller is
    /// the caller middleware's (<c>[NotBody] Person caller</c>): nobody marks for another.
    /// </summary>
    public static async Task<(ProblemDetails, AgentDefinition?, SkillDigestRead?)> LoadAsync(string agentId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var agentRead = batch.Load<AgentDefinition>(agentId);
        var readRead = batch.Load<SkillDigestRead>(SkillDigestRead.IdFor(caller.Id, agentId));
        await batch.Execute(ct);
        var agent = await agentRead;
        if (agent is null || agent.OrgId != caller.OrgId || (agent.OwnerPersonId is { } owner && owner != caller.Id)) return (Refusals.NotFound(), null, null);
        return (WolverineContinue.NoProblems, agent, await readRead);
    }

    /// <summary>Never later than now, nor earlier than it was: what changed since the page was read stays unread. 204.</summary>
    [WolverinePost("/api/agents/{agentId}/skills/seen"), EmptyResponse]
    public static SkillsSeen Post(MarkSkillsSeen cmd, [NotBody] AgentDefinition agent, [NotBody] SkillDigestRead? read, [NotBody] Person caller, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        return new SkillsSeen(caller.Id, agent.Id, cmd.Through < now ? cmd.Through.ToUniversalTime() : now, First: read is null);
    }
}

/// <summary>Moves a person's mark forward, never back, whichever of two pages commits last.</summary>
public sealed record SkillsSeen(Guid Person, string Agent, DateTimeOffset Through, bool First) : IMartenOp
{
    public void Execute(IDocumentSession session)
    {
        var id = SkillDigestRead.IdFor(Person, Agent);
        if (First) session.Store(new SkillDigestRead { Id = id, PersonId = Person, Agent = Agent, SeenAt = Through });
        else session.Patch<SkillDigestRead>(r => r.Id == id && r.SeenAt < Through).Set(r => r.SeenAt, Through);
    }
}
