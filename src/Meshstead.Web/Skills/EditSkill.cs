using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>The version the person opened, and what they changed: null leaves a thing as it is.</summary>
public sealed record EditSkill(int Version, string? Description = null, string? Body = null, string? Note = null, IReadOnlyList<SkillFile>? Files = null);

public static class EditSkillEndpoint
{
    /// <summary>
    /// The gate (<see cref="SkillStore.ActTargetAsync"/>), as Share's and Delete's: a skill the caller may not see is a 404, one they may
    /// see and not edit a 403. Only an allowed caller has the current version and the people's names read.
    /// </summary>
    // Idiom deviation: as ShareSkill's, a Skill or SkillVersion is read only through SkillStore (house rule, ReadPathTests).
    public static async Task<(ProblemDetails, SkillActTarget, SkillActReads)> LoadAsync(Guid skillId, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct)
    {
        var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, SkillAct.Edit, ct);
        var reads = gate == SkillGate.Allowed ? await SkillStore.EditReadsAsync(session, target, ct) : SkillActReads.None;
        return (gate.Problem(), target, reads);
    }

    /// <summary>The one decision (<see cref="SkillStore.Edit"/>): 409 when the skill has moved on, 400 for words that break a rule.</summary>
    public static (ProblemDetails, SkillChange?) Validate(EditSkill cmd, [NotBody] SkillActTarget target, [NotBody] SkillActReads reads,
        [NotBody] Person caller, TimeProvider clock)
    {
        var (answer, write) = SkillStore.Edit(target, reads, new SkillEdit(cmd.Description, cmd.Body, cmd.Note, cmd.Files), cmd.Version, caller, clock.GetUtcNow());
        return (answer.Problem(), write);
    }

    /// <summary>Writes what the decision made, in the endpoint's one commit. 204.</summary>
    [WolverinePut("/api/skills/{skillId}"), EmptyResponse]
    public static SkillChangeOp Put(EditSkill cmd, [NotBody] SkillChange write) => new(write);
}
