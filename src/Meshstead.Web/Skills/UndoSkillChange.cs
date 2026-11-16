using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class UndoSkillChangeEndpoint
{
    /// <summary>
    /// The gate (<see cref="SkillStore.ChangeTargetAsync"/>): the change, its skill, the org and the room, and nothing else. A skill the
    /// caller may not see is an empty 404, one they may see and not undo an empty 403. Only an allowed caller has the version before the
    /// change (or the skill's current one, for its first) and the live skill holding the name read (<see cref="SkillStore.UndoReadsAsync"/>).
    /// </summary>
    public static async Task<(IResult, SkillActTarget, SkillActReads, Person)> LoadAsync(Guid changeId, ClaimsPrincipal user, IQuerySession session,
        CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, target) = await SkillStore.ChangeTargetAsync(session, changeId, caller, ct);
        var reads = gate == SkillGate.Allowed ? await SkillStore.UndoReadsAsync(session, target, ct) : SkillActReads.None;
        return (gate.Answer(), target, reads, caller);
    }

    /// <summary>After the gate: 404 for nothing to undo, 409 for a name taken since or a version no longer kept.</summary>
    public static IResult Validate([NotBody] SkillActTarget target, [NotBody] SkillActReads reads, [NotBody] Person caller, TimeProvider clock) =>
        SkillStore.Undo(target, reads, caller, clock.GetUtcNow()).Answer.Answer();

    /// <summary>Undoes the change (<see cref="SkillStore.Undo"/>), in the endpoint's one commit. 204.</summary>
    [WolverinePost("/api/skill-changes/{changeId}/undo"), EmptyResponse]
    public static SkillChangeOp Post([NotBody] SkillActTarget target, [NotBody] SkillActReads reads, [NotBody] Person caller, TimeProvider clock) =>
        new(SkillStore.Undo(target, reads, caller, clock.GetUtcNow()).Write!);
}
