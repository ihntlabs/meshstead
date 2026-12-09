using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>The version of the skill the person was shown, and optional org-sharing target parameters.</summary>
public sealed record ShareSkill(
    int Version,
    string? Target = null,
    int? ExpectedTargetVersion = null,
    bool? AllAgents = null,
    IReadOnlyList<string>? SharedAgents = null);

/// <summary>The agent's own or org-shared skill that now holds what was shared.</summary>
public sealed record SkillShared(Guid SkillId);

public static class ShareSkillEndpoint
{
    /// <summary>
    /// Parses the target reach (<c>agent</c> default, or <c>org</c>), then runs the exact gate (<see cref="SkillStore.ActTargetAsync"/>
    /// with <see cref="SkillAct.Share"/> or <see cref="SkillAct.ShareToOrg"/>) before loading versions or destination holders.
    /// </summary>
    // Idiom deviation: the skill is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Skill or SkillVersion is read only through SkillStore, which applies SkillReach (house rule, ReadPathTests), so
    // the store's gate inside LoadAsync is the shape, its verdict the ProblemDetails first.
    public static async Task<(ProblemDetails, SkillActTarget, SkillActReads)> LoadAsync(Guid skillId, ShareSkill cmd, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct)
    {
        if (!TryParseTarget(cmd.Target, out var targetReach))
            return (Refusals.BadRequest("target must be 'agent' or 'org'."), SkillActTarget.None, SkillActReads.None);

        var act = targetReach == SkillReachKind.Org ? SkillAct.ShareToOrg : SkillAct.Share;
        var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, act, ct);
        var reads = gate == SkillGate.Allowed
            ? await SkillStore.ShareReadsAsync(session, target, ct, targetReach)
            : SkillActReads.None;
        return (gate.Problem(), target, reads);
    }

    /// <summary>
    /// After the gate, the one decision (<see cref="SkillStore.Share"/>): 409 when the skill is no longer at the version shown, the
    /// destination version changed, the holder is hidden, or the reach is at its 200-skill limit; 400 when selected agents are invalid.
    /// </summary>
    public static (ProblemDetails, SkillChange?) Validate(ShareSkill cmd, [NotBody] SkillActTarget target, [NotBody] SkillActReads reads,
        [NotBody] Person caller, TimeProvider clock)
    {
        TryParseTarget(cmd.Target, out var targetReach);
        var (answer, write) = SkillStore.Share(
            target,
            reads,
            cmd.Version,
            caller,
            clock.GetUtcNow(),
            targetReach,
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

    private static bool TryParseTarget(string? target, out SkillReachKind reach)
    {
        if (string.IsNullOrWhiteSpace(target) || string.Equals(target, "agent", StringComparison.OrdinalIgnoreCase))
        {
            reach = SkillReachKind.Agent;
            return true;
        }
        if (string.Equals(target, "org", StringComparison.OrdinalIgnoreCase))
        {
            reach = SkillReachKind.Org;
            return true;
        }
        reach = default;
        return false;
    }
}
