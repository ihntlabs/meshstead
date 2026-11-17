using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class GetSkillVersionEndpoint
{
    /// <summary>
    /// The gate and the read (<see cref="SkillStore.VersionForViewerAsync"/>): a skill the caller may not see, a removed one, none at all
    /// and a number it never had (or no longer keeps) are each a 404 problem with the fixed RFC body; for a skill they may not see no
    /// version is read. The caller is the caller middleware's. The version is read through <see cref="SkillStore"/> only, never with
    /// <c>[Entity]</c> (the house rule, <c>ReadPathTests</c>).
    /// </summary>
    // Idiom deviation: the version is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Skill or SkillVersion is read only through SkillStore, which applies SkillReach (house rule, ReadPathTests), so
    // the store's read inside LoadAsync is the shape, its verdict the ProblemDetails first.
    public static async Task<(ProblemDetails, SkillVersion?)> LoadAsync(Guid skillId, int number, [NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var version = await SkillStore.VersionForViewerAsync(session, skillId, number, caller, ct);
        return (version is null ? Refusals.NotFound() : WolverineContinue.NoProblems, version);
    }

    /// <summary>Version <c>number</c> in full: name, description, steps, files and (for someone in the skill's own room) its note.</summary>
    [WolverineGet("/api/skills/{skillId}/versions/{number}")]
    public static SkillVersionView Get([NotBody] SkillVersion version) => SkillViews.Version(version);
}
