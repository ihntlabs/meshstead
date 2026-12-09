using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>The version of the skill the person was shown, and optional library assignment parameters.</summary>
public sealed record ShareSkill(
    int Version,
    int? ExpectedTargetVersion = null,
    bool? AllAgents = null,
    IReadOnlyList<string>? SharedAgents = null);

/// <summary>The shared library skill that now holds what was shared.</summary>
public sealed record SkillShared(Guid SkillId);

public static class ShareSkillEndpoint
{
    /// <summary>
    /// Runs the exact gate (<see cref="SkillStore.ActTargetAsync"/> with <see cref="SkillAct.Share"/>) and non-admin cross-agent
    /// check BEFORE loading versions or destination holders.
    /// </summary>
    // Idiom deviation: the skill is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Skill or SkillVersion is read only through SkillStore, which applies SkillReach (house rule, ReadPathTests), so
    // the store's gate inside LoadAsync is the shape, its verdict the ProblemDetails first.
    public static async Task<(ProblemDetails, SkillActTarget, SkillActReads)> LoadAsync(Guid skillId, ShareSkill cmd, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct)
    {
        var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, SkillAct.Share, ct);
        if (gate != SkillGate.Allowed)
            return (gate.Problem(), SkillActTarget.None, SkillActReads.None);

        if (caller.Role != OrgRole.Admin
            && (cmd.AllAgents == true
                || (cmd.SharedAgents is not null
                    && cmd.SharedAgents.Any(id => !string.IsNullOrWhiteSpace(id) && !string.Equals(id, target.Skill!.Agent, StringComparison.Ordinal)))))
        {
            return (Refusals.Forbidden(), SkillActTarget.None, SkillActReads.None);
        }

        target = target with { Agents = await SkillStore.LiveAgentsAsync(session, caller.OrgId, ct) };
        var reads = await SkillStore.ShareReadsAsync(session, target, ct);
        return (WolverineContinue.NoProblems, target, reads);
    }

    /// <summary>
    /// After the gate, the one decision (<see cref="SkillStore.Share"/>): 409 when the skill is no longer at the version shown, the
    /// destination version changed, the holder is hidden, or the library is at its 200-skill limit; 403 when a non-admin targets
    /// other agents; 400 when selected agents are invalid.
    /// </summary>
    public static (ProblemDetails, SkillChange?) Validate(ShareSkill cmd, [NotBody] SkillActTarget target, [NotBody] SkillActReads reads,
        [NotBody] Person caller, TimeProvider clock)
    {
        var (answer, write) = SkillStore.Share(
            target,
            reads,
            cmd.Version,
            caller,
            clock.GetUtcNow(),
            cmd.ExpectedTargetVersion,
            cmd.AllAgents,
            cmd.SharedAgents);
        return (answer.Problem(), write);
    }

    /// <summary>
    /// Writes what the decision made, in the endpoint's one commit. 200 with the destination skill, also when the share changed nothing.
    /// </summary>
    [WolverinePost("/api/skills/{skillId}/share")]
    public static (SkillShared, SkillChangeOp) Post(ShareSkill cmd, [NotBody] SkillChange write) =>
        (new SkillShared(write.Head!.Id), new SkillChangeOp(write));
}
