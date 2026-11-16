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

    /// <summary>
    /// After the gate, the one decision (<see cref="SkillStore.Undo"/>): 404 for nothing to undo, 409 for a name taken since, a version
    /// no longer kept or a conversation that has its 200 skills again; else what to write (only the change's mark, for an undo that would
    /// change nothing), for the method.
    /// </summary>
    public static (IResult, SkillChange?) Validate([NotBody] SkillActTarget target, [NotBody] SkillActReads reads, [NotBody] Person caller,
        TimeProvider clock)
    {
        var (answer, write) = SkillStore.Undo(target, reads, caller, clock.GetUtcNow());
        return (answer.Answer(), write);
    }

    /// <summary>Writes what the decision made, in the endpoint's one commit. 204.</summary>
    [WolverinePost("/api/skill-changes/{changeId}/undo"), EmptyResponse]
    public static SkillChangeOp Post([NotBody] SkillChange write) => new(write);
}
