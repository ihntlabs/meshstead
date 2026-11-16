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

    /// <summary>
    /// After the gate, the one decision (<see cref="SkillStore.Share"/>): 409 when the skill is no longer at the version shown, the
    /// agent's own skill of the name is hidden from the caller, or the agent has its 200 skills of its own; else what to write (nothing
    /// new, for a share that would change nothing), for the method.
    /// </summary>
    public static (IResult, SkillChange?) Validate(ShareSkill cmd, [NotBody] SkillActTarget target, [NotBody] SkillActReads reads,
        [NotBody] Person caller, TimeProvider clock)
    {
        var (answer, write) = SkillStore.Share(target, reads, cmd.Version, caller, clock.GetUtcNow());
        return (answer.Answer(), write);
    }

    /// <summary>
    /// Writes what the decision made (what the person was shown, as the agent's own skill of that name, and the source's mark), in the
    /// endpoint's one commit. 200 with the agent's own skill, also when the share changed nothing. <paramref name="cmd"/> is taken only
    /// so the chain reads its body first.
    /// </summary>
    [WolverinePost("/api/skills/{skillId}/share")]
    public static (SkillShared, SkillChangeOp) Post(ShareSkill cmd, [NotBody] SkillChange write) =>
        (new SkillShared((write.Head ?? write.Unchanged)!.Id), new SkillChangeOp(write));
}
