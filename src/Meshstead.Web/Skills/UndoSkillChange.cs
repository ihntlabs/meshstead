using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class UndoSkillChangeEndpoint
{
    /// <summary>
    /// The gate (<see cref="SkillStore.ChangeTargetAsync"/>): the change, its skill, the org and the room, and nothing else. A skill the
    /// caller may not see is a 404 problem, one they may see and not undo a 403 problem, each with the fixed RFC body
    /// (<see cref="SkillActAnswers.Problem(SkillGate)"/>). Only an allowed caller has the version before the change (or the skill's
    /// current one, for its first) and the live skill holding the name read (<see cref="SkillStore.UndoReadsAsync"/>); a refused one is
    /// handed <see cref="SkillActTarget.None"/> and <see cref="SkillActReads.None"/>. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>; the route has no body, so it is what keeps the caller from being taken for one). The change and its
    /// skill are read through the store's gate, never with <c>[Entity]</c>: a guarded skill document is read only through
    /// <see cref="SkillStore"/>.
    /// </summary>
    // Idiom deviation: the skill is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Skill or SkillVersion is read only through SkillStore, which applies SkillReach (house rule, ReadPathTests), so
    // the store's gate inside LoadAsync is the shape, its verdict the ProblemDetails first.
    public static async Task<(ProblemDetails, SkillActTarget, SkillActReads)> LoadAsync(Guid changeId, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct)
    {
        var (gate, target) = await SkillStore.ChangeTargetAsync(session, changeId, caller, ct);
        var reads = gate == SkillGate.Allowed ? await SkillStore.UndoReadsAsync(session, target, ct) : SkillActReads.None;
        return (gate.Problem(), target, reads);
    }

    /// <summary>
    /// After the gate, the one decision (<see cref="SkillStore.Undo"/>): a 404 problem (the fixed RFC body) for nothing to undo, 409 for a
    /// name taken since, a version no longer kept or a conversation that has its 200 skills again; else what to write (only the change's
    /// mark, for an undo that would change nothing), for the method (<see cref="SkillActAnswers.Problem(SkillActAnswer)"/>).
    /// </summary>
    public static (ProblemDetails, SkillChange?) Validate([NotBody] SkillActTarget target, [NotBody] SkillActReads reads, [NotBody] Person caller,
        TimeProvider clock)
    {
        var (answer, write) = SkillStore.Undo(target, reads, caller, clock.GetUtcNow());
        return (answer.Problem(), write);
    }

    /// <summary>Writes what the decision made, in the endpoint's one commit. 204.</summary>
    [WolverinePost("/api/skill-changes/{changeId}/undo"), EmptyResponse]
    public static SkillChangeOp Post([NotBody] SkillChange write) => new(write);
}
