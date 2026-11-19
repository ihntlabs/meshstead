using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>
/// An admin's edit of an agent. <paramref name="Containers"/> is the agent's container flag (<see cref="AgentDefinition.MachineContainers"/>):
/// whether it may run containers inside its machine. Null, a body that does not say, leaves it as it is.
/// </summary>
public sealed record UpdateAgent(string DisplayName, string Soul, string Provider, string Model,
    List<string>? Tools = null, int? ContextWindow = null, int? CommandSeconds = null, string? Role = null, bool? Containers = null);

public static class UpdateAgentEndpoint
{
    /// <summary>Turning containers on over a sandbox whose runtime image has no <c>meshstead.containers=1</c> label (its <see cref="MachineInfo"/>).</summary>
    public const string ImageWithoutContainers =
        "The sandbox's runtime image is from before containers; rebuild it (see the README) to turn them on.";
    /// <summary>Turning containers on while the sandbox does not answer (or none is set up).</summary>
    public const string SandboxUnreachable = "The sandbox can't be reached, so containers can't be turned on.";
    /// <summary>Turning containers on over a sandbox from before protocol 3, which ignores the container flag.</summary>
    public const string SandboxTooOld = "Update the sandbox to turn on containers.";

    /// <summary>
    /// The agent the id names in the caller's org, or the fixed 404 (<see cref="Refusals.NotFound"/>), the same bytes for an id that names
    /// nothing and for another org's agent (not told apart; skill wolverine-http-return-types: a <c>ProblemDetails</c> first in a
    /// <c>LoadAsync</c> tuple). The caller is the caller middleware's (<c>[NotBody] Person caller</c>); the admin policy has already refused
    /// anyone else, so a member never reaches this.
    /// </summary>
    // Idiom deviation: the agent is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence): another org's agent must be
    // the same 404 as a missing one, which [Entity] alone cannot tell; this is the org check AdminPauseJobEndpoint.LoadAsync makes.
    public static async Task<(ProblemDetails, AgentDefinition?)> LoadAsync(string id, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        return agent is null || agent.OrgId != caller.OrgId ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, agent);
    }

    /// <summary>
    /// The agent rules (a 400 with their sentence), then, only when this turns containers on (off before, true now), the sandbox: one that
    /// cannot be reached, is older than protocol 3, or whose image has no containers is a 409 with the sentence that says so. Turning them
    /// off, or saving an agent that has them on already, never asks the sandbox, so an admin can always untick and edit.
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(UpdateAgent cmd, [NotBody] AgentDefinition agent, IAgentChatClientFactory providers,
        IToolCatalog catalog, ISandboxClient sandbox, CancellationToken ct) =>
        await AgentRules.CheckAsync(cmd.DisplayName, cmd.Soul, cmd.Role, cmd.Provider, cmd.Model, providers, cmd.Tools, cmd.ContextWindow, cmd.CommandSeconds, catalog, ct)
        ?? await AgentRules.CheckModelAsync(cmd.Provider, cmd.Model, providers, ct)
        ?? (cmd.Containers == true && !agent.MachineContainers ? await ContainersRefusalAsync(sandbox, ct) : null)
        ?? WolverineContinue.NoProblems;

    /// <summary>Why the sandbox cannot take containers now, or null when it can.</summary>
    private static async Task<ProblemDetails?> ContainersRefusalAsync(ISandboxClient sandbox, CancellationToken ct)
    {
        SandboxStatus status;
        try
        {
            status = await sandbox.StatusAsync(ct);
        }
        catch (SandboxUnavailableException)
        {
            return Refusals.Conflict(SandboxUnreachable);
        }
        if (status.Protocol < SandboxProtocol.Current) return Refusals.Conflict(SandboxTooOld);
        return status.Machine is { ImageHasContainers: true } ? null : Refusals.Conflict(ImageWithoutContainers);
    }

    /// <summary>
    /// Saves an agent of the caller's org (the one <see cref="LoadAsync"/> found), stored in the endpoint's one commit
    /// (<see cref="Storage.Store{T}"/>). When the container flag changes it also leaves one <see cref="AgentAudit"/> row (who and when, ids
    /// only) in the same commit; a request that leaves it out or sets it to what it is leaves none. The core sends the stored flag to the
    /// sandbox on every request for the agent's workspaces (<see cref="MartenMachineFlags"/>), so the next one after an untick replaces the
    /// machine with the normal seal. Admin only. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/agents/{id}"), EmptyResponse]
    public static (Store<AgentDefinition>, IStorageAction<AgentAudit>) Put(UpdateAgent cmd, [NotBody] AgentDefinition agent, [NotBody] Person caller, TimeProvider clock)
    {
        agent.DisplayName = cmd.DisplayName.Trim();
        agent.Soul = cmd.Soul ?? "";
        agent.Provider = cmd.Provider;
        agent.Model = cmd.Model.Trim();
        agent.Tools = AgentRules.StoredTools(cmd.Tools);
        agent.ContextWindow = cmd.ContextWindow;
        agent.CommandSeconds = cmd.CommandSeconds;
        agent.Role = cmd.Role?.Trim() ?? "";
        var containers = cmd.Containers ?? agent.MachineContainers;
        var changed = containers != agent.MachineContainers;
        agent.MachineContainers = containers;
        return (Storage.Store(agent), changed
            ? Storage.Insert(AgentAudit.Of(agent.OrgId, agent.Id, containers ? AgentAuditKind.ContainersOn : AgentAuditKind.ContainersOff, caller.Id, clock.GetUtcNow()))
            : Storage.Nothing<AgentAudit>());
    }
}
