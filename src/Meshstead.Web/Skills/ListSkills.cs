using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Skills;

public static class ListSkillsEndpoint
{
    /// <summary>
    /// The gate, then the reads (A-frame: the method below only maps). The agent is Wolverine's optional load of the route's id
    /// (<c>[Entity(Required = false)]</c>): one that does not exist and one of another org are the same 404 problem with the fixed RFC
    /// body, and nothing else is read. Otherwise the store's listing for the caller (<see cref="SkillStore.ListForViewerAsync"/>: only
    /// what <see cref="SkillReach.Visible"/> lets them see; for an admin, counts of the rest) and the org's names. The caller is the caller
    /// middleware's (<c>[NotBody] Person caller</c>). Skills are read through <see cref="SkillStore"/> only, never with <c>[Entity]</c>
    /// (the house rule, <c>ReadPathTests</c>).
    /// </summary>
    public static async Task<(ProblemDetails, SkillListing?, AuthorNames?)> LoadAsync([Entity("agentId", Required = false)] AgentDefinition? agent,
        [NotBody] Person caller, IQuerySession session, IBundledSkills bundled, CancellationToken ct)
    {
        if (agent is null || agent.OrgId != caller.OrgId) return (Refusals.NotFound(), null, null);
        var listing = await SkillStore.ListForViewerAsync(session, bundled, new AgentId(agent.Id), caller, ct);
        return (WolverineContinue.NoProblems, listing, await AuthorNames.LoadAsync(session, caller.OrgId, ct));
    }

    /// <summary>The agent's skills the caller may see, by name; for an admin, how many each room holds that they may not; the bundled ones.</summary>
    // A read: the optional [Entity] load of the agent would otherwise make the chain transactional (AutoApplyTransactions treats it as a
    // persistence dependency), so it would commit its session and flush the outbox (skill wolverine-http-fundamentals, "QUERY and
    // transactional middleware": a read made transactional is "a footgun to avoid").
    [NonTransactional]
    [WolverineGet("/api/agents/{agentId}/skills")]
    public static SkillsView Get([NotBody] SkillListing listing, [NotBody] AuthorNames names, [NotBody] Person caller) =>
        SkillViews.List(listing, names, caller);
}
