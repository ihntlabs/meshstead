using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>JSON body for <c>POST /api/skills/shared</c>.</summary>
public sealed record CreateSharedSkillRequest(
    string? Name,
    string? Description,
    string? Body,
    IReadOnlyList<SkillFile>? Files = null,
    bool AllAgents = false,
    IReadOnlyList<string>? SharedAgents = null);

public static class CreateSharedSkillEndpoint
{
    /// <summary>
    /// Admin-only gate and reads for creating a brand-new skill directly in <c>library</c> scope.
    /// Admin authority is checked before payload validation errors are returned.
    /// </summary>
    // Idiom deviation: Skill and SkillVersion are read only through SkillStore (ReadPathTests).
    public static async Task<(ProblemDetails, SharedSkillPackInput?, SkillActTarget, SkillActReads)> LoadAsync(
        CreateSharedSkillRequest cmd,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var (gate, target) = await SkillStore.ImportTargetAsync(session, default, "library", null, caller, ct);
        if (gate != SkillGate.Allowed)
            return (gate.Problem(), null, SkillActTarget.None, SkillActReads.None);

        var packResult = SkillPackCodec.BuildPack(cmd.Name, cmd.Description, cmd.Body, cmd.Files);
        if (!packResult.Ok)
            return (Refusals.BadRequest(packResult.Error!), null, SkillActTarget.None, SkillActReads.None);

        var pack = packResult.Value!;
        var reads = await SkillStore.ImportReadsAsync(session, caller.OrgId, default, SkillReach.Library, pack.Name, ct);
        return (WolverineContinue.NoProblems, new SharedSkillPackInput(pack, cmd.AllAgents, cmd.SharedAgents ?? []), target, reads);
    }

    /// <summary>Validates org agents and runs <see cref="SkillStore.Create"/> in <c>library</c> scope (409 on duplicate name).</summary>
    public static (ProblemDetails, SkillChange?) Validate(
        [NotBody] SharedSkillPackInput input,
        [NotBody] SkillActTarget target,
        [NotBody] SkillActReads reads,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var (answer, write) = SkillStore.Create(
            default,
            target,
            reads,
            input.Pack,
            caller,
            clock.GetUtcNow(),
            explicitAssignment: true,
            allAgents: input.AllAgents,
            sharedAgents: input.SharedAgents);
        return (answer.Problem(), write);
    }

    /// <summary>Commits the created shared skill and version 1 in the endpoint's single Marten transaction.</summary>
    [WolverinePost("/api/skills/shared")]
    public static (SkillCreated, SkillChangeOp) Post(CreateSharedSkillRequest cmd, [NotBody] SkillChange write) =>
        (new SkillCreated(write.Head!.Id, write.Head.Name, write.Head.Version), new SkillChangeOp(write));
}
