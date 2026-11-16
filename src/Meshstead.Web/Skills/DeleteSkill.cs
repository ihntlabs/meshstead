using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class DeleteSkillEndpoint
{
    /// <summary>
    /// The gate (<see cref="SkillStore.ActTargetAsync"/>): the skill, the org and the room, and nothing else, and nothing after it: a
    /// skill the caller may not see is an empty 404, one they may see and not erase an empty 403. A skill the agent already removed is
    /// judged as if it were live, so a person may still erase it for good.
    /// </summary>
    public static async Task<(IResult, SkillActTarget)> LoadAsync(Guid skillId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, SkillAct.Erase, ct);
        return (gate.Answer(), target);
    }

    /// <summary>Erases the skill and every version of it (<see cref="SkillStore.Erase"/>), in the endpoint's one commit. 204.</summary>
    [WolverineDelete("/api/skills/{skillId}"), EmptyResponse]
    public static SkillChangeOp Delete([NotBody] SkillActTarget target) => new(SkillStore.Erase(target));
}
