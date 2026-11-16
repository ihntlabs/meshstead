using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>The version of the skill the person was shown.</summary>
public sealed record ShareSkill(int Version);

/// <summary>The agent's own skill that now holds what was shared.</summary>
public sealed record SkillShared(Guid SkillId);

public static class ShareSkillEndpoint
{
    /// <summary>
    /// The gate (<see cref="SkillStore.ActTargetAsync"/>): the skill, the org and the room, and nothing else. A skill the caller may not
    /// see is an empty 404, one they may see and not share an empty 403. Only an allowed caller has the skill's current version, the
    /// agent's own skill of that name and the count read (<see cref="SkillStore.ShareReadsAsync"/>).
    /// </summary>
    public static async Task<(IResult, SkillActTarget, SkillActReads, Person)> LoadAsync(Guid skillId, ClaimsPrincipal user, IQuerySession session,
        CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, SkillAct.Share, ct);
        var reads = gate == SkillGate.Allowed ? await SkillStore.ShareReadsAsync(session, target, ct) : SkillActReads.None;
        return (gate.Answer(), target, reads, caller);
    }

    /// <summary>After the gate: 409 when the skill is no longer at the version shown, or the agent has its 200 skills of its own.</summary>
    public static IResult Validate(ShareSkill cmd, [NotBody] SkillActTarget target, [NotBody] SkillActReads reads, [NotBody] Person caller,
        TimeProvider clock) =>
        SkillStore.Share(target, reads, cmd.Version, caller, clock.GetUtcNow()).Answer.Answer();

    /// <summary>
    /// Shares what the person was shown (<see cref="SkillStore.Share"/>) as the agent's own skill of that name, and marks the source,
    /// in the endpoint's one commit. 200 with the agent's own skill.
    /// </summary>
    [WolverinePost("/api/skills/{skillId}/share")]
    public static (SkillShared, SkillChangeOp) Post(ShareSkill cmd, [NotBody] SkillActTarget target, [NotBody] SkillActReads reads,
        [NotBody] Person caller, TimeProvider clock)
    {
        var write = SkillStore.Share(target, reads, cmd.Version, caller, clock.GetUtcNow()).Write!;
        return (new SkillShared(write.Head!.Id), new SkillChangeOp(write));
    }
}
