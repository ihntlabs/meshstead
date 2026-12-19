using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Skills;

/// <summary>JSON body for <c>POST /api/agents/{agentId}/skills</c>.</summary>
public sealed record CreateSkillRequest(
    string? Name,
    string? Description,
    string? Body,
    IReadOnlyList<SkillFile>? Files = null,
    string? Scope = null,
    Guid? RoomId = null);

/// <summary>Response for a newly created skill.</summary>
public sealed record SkillCreated(Guid SkillId, string Name, int Version);

public static class CreateSkillEndpoint
{
    /// <summary>
    /// Gate and reads for creating a new skill in an agent's conversation or the shared library.
    /// Authority is checked before payload validation errors are returned.
    /// </summary>
    // Idiom deviation: Skill and SkillVersion are read only through SkillStore (ReadPathTests).
    public static async Task<(ProblemDetails, SkillPackInput?, SkillActTarget, SkillActReads)> LoadAsync(
        [Entity("agentId", Required = false)] AgentDefinition? agent,
        CreateSkillRequest cmd,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (agent is null || agent.OrgId != caller.OrgId || (agent.OwnerPersonId is { } owner && owner != caller.Id))
            return (Refusals.NotFound(), null, SkillActTarget.None, SkillActReads.None);

        if (string.Equals(cmd.Scope, "room", StringComparison.OrdinalIgnoreCase) && cmd.RoomId is null)
            return (Refusals.BadRequest("roomId is required when scope is 'room'."), null, SkillActTarget.None, SkillActReads.None);

        var agentId = new AgentId(agent.Id);
        var (gate, target) = await SkillStore.ImportTargetAsync(session, agentId, cmd.Scope, cmd.RoomId, caller, ct);
        if (gate != SkillGate.Allowed)
            return (gate.Problem(), null, SkillActTarget.None, SkillActReads.None);

        if (!string.IsNullOrEmpty(cmd.Scope)
            && !string.Equals(cmd.Scope, "library", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cmd.Scope, "room", StringComparison.OrdinalIgnoreCase))
        {
            return (Refusals.BadRequest("scope must be 'library' or 'room'."), null, SkillActTarget.None, SkillActReads.None);
        }

        var packResult = SkillPackCodec.BuildPack(cmd.Name, cmd.Description, cmd.Body, cmd.Files);
        if (!packResult.Ok)
            return (Refusals.BadRequest(packResult.Error!), null, SkillActTarget.None, SkillActReads.None);

        var pack = packResult.Value!;
        var reach = target.Room is { } room ? SkillReach.InRoom(new RoomId(room.Id)) : SkillReach.Library;
        var reads = await SkillStore.ImportReadsAsync(session, caller.OrgId, agentId, reach, pack.Name, ct);
        return (WolverineContinue.NoProblems, new SkillPackInput(agentId, pack, cmd.Scope), target, reads);
    }

    /// <summary>Runs <see cref="SkillStore.Create"/> (returns 409 Conflict if a live skill already holds the name).</summary>
    public static (ProblemDetails, SkillChange?) Validate(
        [NotBody] SkillPackInput input,
        [NotBody] SkillActTarget target,
        [NotBody] SkillActReads reads,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var (answer, write) = SkillStore.Create(
            input.AgentId,
            target,
            reads,
            input.Pack,
            caller,
            clock.GetUtcNow(),
            explicitAssignment: false);
        return (answer.Problem(), write);
    }

    /// <summary>Commits the created skill and version 1 in the endpoint's single Marten transaction.</summary>
    [WolverinePost("/api/agents/{agentId}/skills")]
    public static (SkillCreated, SkillChangeOp) Post(CreateSkillRequest cmd, [NotBody] SkillChange write) =>
        (new SkillCreated(write.Head!.Id, write.Head.Name, write.Head.Version), new SkillChangeOp(write));
}
