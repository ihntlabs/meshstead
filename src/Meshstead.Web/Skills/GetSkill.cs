using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class GetSkillEndpoint
{
    /// <summary>
    /// The gate and the reads (<see cref="SkillStore.ForViewerAsync"/>): a skill the caller may not see, a removed one and none at all are
    /// each a 404 problem with the fixed RFC body, read nothing past the skill and the org. Otherwise the skill, its current version and its
    /// history (the cited lines through <see cref="IConversationReader"/>), and the org's names. The caller is the caller middleware's.
    /// The skill is read through <see cref="SkillStore"/> only, never with <c>[Entity]</c> (the house rule, <c>ReadPathTests</c>).
    /// </summary>
    // Idiom deviation: the skill is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Skill or SkillVersion is read only through SkillStore, which applies SkillReach (house rule, ReadPathTests), so
    // the store's read inside LoadAsync is the shape, its verdict the ProblemDetails first.
    public static async Task<(ProblemDetails, ShownSkill?, AuthorNames?)> LoadAsync(Guid skillId, [NotBody] Person caller, IQuerySession session,
        IConversationReader reader, CancellationToken ct)
    {
        if (await SkillStore.ForViewerAsync(session, reader, skillId, caller, ct) is not { } shown) return (Refusals.NotFound(), null, null);
        return (WolverineContinue.NoProblems, shown, await AuthorNames.LoadAsync(session, caller.OrgId, ct));
    }

    /// <summary>The skill's page: its row, its content (the note only for someone in its own room), its files by size, and its history.</summary>
    [WolverineGet("/api/skills/{skillId}")]
    public static SkillPage Get([NotBody] ShownSkill shown, [NotBody] AuthorNames names, [NotBody] Person caller) =>
        SkillViews.Page(shown, names, caller);
}
