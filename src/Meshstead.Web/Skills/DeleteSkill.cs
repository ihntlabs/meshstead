using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class DeleteSkillEndpoint
{
    /// <summary>
    /// The gate (<see cref="SkillStore.ActTargetAsync"/>): the skill, the org and the room, and nothing else, and nothing after it: a
    /// skill the caller may not see is a 404 problem, one they may see and not erase a 403 problem, each with the fixed RFC body
    /// (<see cref="SkillActAnswers.Problem(SkillGate)"/>). A skill the agent already removed is judged as if it were live, so a person may
    /// still erase it for good. The caller is the caller middleware's (<c>[NotBody] Person caller</c>); the target is handed on to the
    /// method only when allowed (<see cref="SkillActTarget.None"/> otherwise). The skill is read through the store's gate, never with
    /// <c>[Entity]</c>: a guarded skill document is read only through <see cref="SkillStore"/>.
    /// </summary>
    // Idiom deviation: the skill is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Skill or SkillVersion is read only through SkillStore, which applies SkillReach (house rule, ReadPathTests), so
    // the store's gate inside LoadAsync is the shape, its verdict the ProblemDetails first.
    public static async Task<(ProblemDetails, SkillActTarget)> LoadAsync(Guid skillId, [NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, SkillAct.Erase, ct);
        return (gate.Problem(), target);
    }

    /// <summary>Erases the skill and every version of it (<see cref="SkillStore.Erase"/>), in the endpoint's one commit. 204.</summary>
    [WolverineDelete("/api/skills/{skillId}"), EmptyResponse]
    public static SkillChangeOp Delete([NotBody] SkillActTarget target) => new(SkillStore.Erase(target));
}
