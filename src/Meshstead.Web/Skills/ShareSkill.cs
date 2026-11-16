using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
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
    /// see is a 404 problem, one they may see and not share a 403 problem, each with the fixed RFC body
    /// (<see cref="SkillActAnswers.Problem(SkillGate)"/>). Only an allowed caller has the skill's current version, the agent's own skill of
    /// that name and the count read (<see cref="SkillStore.ShareReadsAsync"/>); a refused one is handed <see cref="SkillActTarget.None"/>
    /// and <see cref="SkillActReads.None"/>. The caller is the caller middleware's (<c>[NotBody] Person caller</c>). The skill is read
    /// through the store's gate, never with <c>[Entity]</c>: a guarded skill document is read only through <see cref="SkillStore"/>.
    /// </summary>
    // Idiom deviation: the skill is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Skill or SkillVersion is read only through SkillStore, which applies SkillReach (house rule, ReadPathTests), so
    // the store's gate inside LoadAsync is the shape, its verdict the ProblemDetails first.
    public static async Task<(ProblemDetails, SkillActTarget, SkillActReads)> LoadAsync(Guid skillId, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct)
    {
        var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, SkillAct.Share, ct);
        var reads = gate == SkillGate.Allowed ? await SkillStore.ShareReadsAsync(session, target, ct) : SkillActReads.None;
        return (gate.Problem(), target, reads);
    }

    /// <summary>
    /// After the gate, the one decision (<see cref="SkillStore.Share"/>): 409 when the skill is no longer at the version shown, the
    /// agent's own skill of the name is hidden from the caller, or the agent has its 200 skills of its own; else what to write (nothing
    /// new, for a share that would change nothing), for the method (<see cref="SkillActAnswers.Problem(SkillActAnswer)"/>).
    /// </summary>
    public static (ProblemDetails, SkillChange?) Validate(ShareSkill cmd, [NotBody] SkillActTarget target, [NotBody] SkillActReads reads,
        [NotBody] Person caller, TimeProvider clock)
    {
        var (answer, write) = SkillStore.Share(target, reads, cmd.Version, caller, clock.GetUtcNow());
        return (answer.Problem(), write);
    }

    /// <summary>
    /// Writes what the decision made (what the person was shown, as the agent's own skill of that name, and the source's mark), in the
    /// endpoint's one commit. 200 with the agent's own skill, also when the share changed nothing. <paramref name="cmd"/> is taken only
    /// so the chain reads its body first.
    /// </summary>
    [WolverinePost("/api/skills/{skillId}/share")]
    public static (SkillShared, SkillChangeOp) Post(ShareSkill cmd, [NotBody] SkillChange write) =>
        (new SkillShared(write.Head!.Id), new SkillChangeOp(write));
}
