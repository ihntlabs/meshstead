using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class ListSkillsEndpoint
{
    /// <summary>
    /// The gate, then the reads (A-frame: the method below only maps). An agent that is not one of the caller's org is a 404 problem with
    /// the fixed RFC body, read nothing past the agent (<see cref="SkillAgentGate"/>). Otherwise the store's listing for the caller
    /// (<see cref="SkillStore.ListForViewerAsync"/>: only what <see cref="SkillReach.Visible"/> lets them see; for an admin, counts of the
    /// rest) and the org's names. The caller is the caller middleware's (<c>[NotBody] Person caller</c>). Skills are read through
    /// <see cref="SkillStore"/> only, never with <c>[Entity]</c> (the house rule, <c>ReadPathTests</c>).
    /// </summary>
    public static async Task<(ProblemDetails, SkillListing?, AuthorNames?)> LoadAsync(string agentId, [NotBody] Person caller, IQuerySession session,
        IBundledSkills bundled, CancellationToken ct)
    {
        if (await SkillAgentGate.OfCallersOrgAsync(session, agentId, caller, ct) is not { } agent) return (Refusals.NotFound(), null, null);
        var listing = await SkillStore.ListForViewerAsync(session, bundled, agent, caller, ct);
        return (WolverineContinue.NoProblems, listing, await AuthorNames.LoadAsync(session, caller.OrgId, ct));
    }

    /// <summary>The agent's skills the caller may see, by name; for an admin, how many each room holds that they may not; the bundled ones.</summary>
    [WolverineGet("/api/agents/{agentId}/skills")]
    public static SkillsView Get([NotBody] SkillListing listing, [NotBody] AuthorNames names, [NotBody] Person caller) =>
        SkillViews.List(listing, names, caller);
}
