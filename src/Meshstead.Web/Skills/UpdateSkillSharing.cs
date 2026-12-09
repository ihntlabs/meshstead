using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>Request body for <c>PUT /api/skills/{skillId}/sharing</c>.</summary>
public sealed record UpdateSkillSharing(int SharingRevision, bool AllAgents, IReadOnlyList<string>? SharedAgents = null);

/// <summary>Response for <c>PUT /api/skills/{skillId}/sharing</c>.</summary>
public sealed record SkillSharingUpdated(Guid SkillId, int SharingRevision, bool AllAgents, IReadOnlyList<string> SharedAgents);

public static class UpdateSkillSharingEndpoint
{
    /// <summary>
    /// Gate (<see cref="SkillStore.ActTargetAsync"/> with <see cref="SkillAct.ManageSharing"/>): hidden/missing skills are 404,
    /// non-admin or non-library skills are 403. Loads org <see cref="Agents.AgentDefinition"/> rows for validation.
    /// </summary>
    // Idiom deviation: Skill and SkillVersion are read only through SkillStore (ReadPathTests).
    public static async Task<(ProblemDetails, SkillActTarget)> LoadAsync(Guid skillId, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct)
    {
        var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, SkillAct.ManageSharing, ct);
        return (gate.Problem(), target);
    }

    /// <summary>
    /// Validates <see cref="UpdateSkillSharing.SharingRevision"/> and org agent ids via <see cref="SkillStore.UpdateSharing"/>.
    /// </summary>
    public static (ProblemDetails, SkillChange?) Validate(UpdateSkillSharing cmd, [NotBody] SkillActTarget target, TimeProvider clock)
    {
        var (answer, write) = SkillStore.UpdateSharing(target, cmd.SharingRevision, cmd.AllAgents, cmd.SharedAgents ?? [], clock.GetUtcNow());
        return (answer.Problem(), write);
    }

    /// <summary>Commits the updated agent assignment in the endpoint's single Marten transaction.</summary>
    [WolverinePut("/api/skills/{skillId}/sharing")]
    public static (SkillSharingUpdated, SkillChangeOp) Put(UpdateSkillSharing cmd, [NotBody] SkillChange write)
    {
        var head = write.Head!;
        return (new SkillSharingUpdated(head.Id, head.SharingRevision, head.AllAgents, head.SharedAgents), new SkillChangeOp(write));
    }
}
