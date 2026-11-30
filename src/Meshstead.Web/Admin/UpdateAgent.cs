using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Lifecycle;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>
/// An admin's edit of an agent. <paramref name="Containers"/> is the agent's container flag (<see cref="AgentDefinition.MachineContainers"/>):
/// whether it may run containers inside its machine; <paramref name="SkillReview"/> is whether it reviews its quiet chats to improve its
/// skills (<see cref="AgentDefinition.SkillReviewOff"/>, inverted). Null, a body that does not say, leaves either as it is, and so
/// <paramref name="Fallbacks"/> (the backups, <see cref="AgentDefinition.Fallbacks"/>): an empty list clears them.
/// </summary>
public sealed record UpdateAgent(string DisplayName, string Soul, string Provider, string Model,
    List<string>? Tools = null, int? ContextWindow = null, int? CommandSeconds = null, string? Role = null, bool? Containers = null, bool? SkillReview = null, bool? Learns = null,
    List<ProviderChoice>? Fallbacks = null);

/// <summary>The ids of everyone in the agent's org: whose own workspaces with the agent an untick stops (<see cref="UpdateAgentEndpoint.Put"/>).</summary>
public sealed record AgentOrgPeople(IReadOnlyList<Guid> Ids);

/// <summary>
/// The shared rooms of the agent's org that list the agent (each with the agents it lists), and the org's agents that have containers now:
/// which room machines an untick stops (<see cref="UpdateAgentEndpoint.Put"/>).
/// </summary>
public sealed record AgentRooms(IReadOnlyList<AgentRoom> Rooms, IReadOnlySet<string> Ticked);

/// <summary>A shared room and the agents it lists.</summary>
public sealed record AgentRoom(Guid Id, IReadOnlyList<string> Agents);

public static class UpdateAgentEndpoint
{
    /// <summary>Turning containers on over a sandbox whose runtime image has no <c>meshstead.containers=1</c> label (its <see cref="MachineInfo"/>).</summary>
    public const string ImageWithoutContainers =
        "The sandbox's runtime image is from before containers; rebuild it (see the README) to turn them on.";
    /// <summary>Turning containers on while the sandbox does not answer (or none is set up).</summary>
    public const string SandboxUnreachable = "The sandbox can't be reached, so containers can't be turned on.";
    /// <summary>Turning containers on over a sandbox from before <see cref="ContainersProtocol"/>, which ignores the container flag.</summary>
    public const string SandboxTooOld = "Update the sandbox to turn on containers.";

    /// <summary>
    /// The sandbox protocol that brought the container flag (<see cref="MachineHeader"/>): a sandbox at it or later honours it. Fixed, not
    /// <see cref="SandboxProtocol.Current"/>, so a later protocol does not refuse a sandbox that honours the flag.
    /// </summary>
    public const int ContainersProtocol = 3;

    /// <summary>
    /// The agent the id names in the caller's org, or the fixed 404 (<see cref="Refusals.NotFound"/>), the same bytes for an id that names
    /// nothing and for another org's agent (not told apart; skill wolverine-http-return-types: a <c>ProblemDetails</c> first in a
    /// <c>LoadAsync</c> tuple). The caller is the caller middleware's (<c>[NotBody] Person caller</c>); the admin policy has already refused
    /// anyone else, so a member never reaches this. With it, the ids of the org's people (<see cref="AgentOrgPeople"/>), whose workspaces an
    /// untick stops, and the org's shared rooms that list the agent with the org's agents that have containers (<see cref="AgentRooms"/>),
    /// from which an untick tells the rooms whose machines lose them.
    /// </summary>
    // Idiom deviation: the agent is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence): another org's agent must be
    // the same 404 as a missing one, which [Entity] alone cannot tell; this is the org check AdminPauseJobEndpoint.LoadAsync makes.
    public static async Task<(ProblemDetails, AgentDefinition?, AgentOrgPeople?, AgentRooms?)> LoadAsync(string id, [NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        if (agent is null || agent.OrgId != caller.OrgId) return (Refusals.NotFound(), null, null, null);
        var people = await session.Query<Person>().Where(p => p.OrgId == agent.OrgId).Select(p => p.Id).ToListAsync(ct);
        var rooms = await session.Query<Room>().Where(r => r.OrgId == agent.OrgId && r.Kind == RoomKind.Shared && r.Agents.Contains(agent.Id)).ToListAsync(ct);
        var ticked = await session.Query<AgentDefinition>().Where(a => a.OrgId == agent.OrgId && a.MachineContainers).Select(a => a.Id).ToListAsync(ct);
        return (WolverineContinue.NoProblems, agent, new AgentOrgPeople([.. people]),
            new AgentRooms([.. rooms.Select(r => new AgentRoom(r.Id, [.. r.Agents]))], new HashSet<string>(ticked, StringComparer.Ordinal)));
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
        ?? await AgentRules.CheckFallbacksAsync(cmd.Provider, cmd.Model, cmd.Fallbacks ?? agent.Fallbacks, providers, ct)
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
        if (status.Protocol < ContainersProtocol) return Refusals.Conflict(SandboxTooOld);
        return status.Machine is { ImageHasContainers: true } ? null : Refusals.Conflict(ImageWithoutContainers);
    }

    /// <summary>
    /// Saves an agent of the caller's org (the one <see cref="LoadAsync"/> found), stored in the endpoint's one commit
    /// (<see cref="Storage.Store{T}"/>). When the container flag changes it also leaves one <see cref="AgentAudit"/> row (who and when, ids
    /// only) in the same commit; a request that leaves it out or sets it to what it is leaves none. Turning containers off also sends, in
    /// that commit (the outbox), one <see cref="StopWorkspace"/> for each person's own workspace with the agent, and one for the machine of
    /// each shared room that lists the agent and has no other agent with containers (its flag turns off with this one): the sandbox removes each
    /// machine, which ends what runs in it at once, as turning workspace network off cuts its connections. The stop's request already
    /// carries the new <c>n=0</c> (the core sends the stored flag on every request, <see cref="MartenMachineFlags"/>), and the next command
    /// makes a machine with the normal seal. A stop the sandbox does not answer is not retried (<see cref="StopWorkspaceHandler"/>): that
    /// machine is replaced at its next command, and a restart of the sandbox stops every machine anyway. Turning them on sends nothing.
    /// Admin only. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/agents/{id}"), EmptyResponse]
    public static (Store<AgentDefinition>, IStorageAction<AgentAudit>, OutgoingMessages) Put(UpdateAgent cmd, [NotBody] AgentDefinition agent,
        [NotBody] AgentOrgPeople people, [NotBody] AgentRooms rooms, [NotBody] Person caller, TimeProvider clock)
    {
        agent.DisplayName = cmd.DisplayName.Trim();
        agent.Soul = cmd.Soul ?? "";
        agent.Provider = cmd.Provider;
        agent.Model = cmd.Model.Trim();
        agent.Tools = AgentRules.StoredTools(cmd.Tools);
        if (cmd.Fallbacks is not null) agent.Fallbacks = AgentRules.StoredFallbacks(cmd.Fallbacks);
        agent.ContextWindow = cmd.ContextWindow;
        agent.CommandSeconds = cmd.CommandSeconds;
        agent.Role = cmd.Role?.Trim() ?? "";
        if (cmd.SkillReview is { } review) agent.SkillReviewOff = !review;
        if (cmd.Learns is { } learns) agent.MemoryLearningOff = !learns;
        var containers = cmd.Containers ?? agent.MachineContainers;
        var changed = containers != agent.MachineContainers;
        agent.MachineContainers = containers;
        OutgoingMessages stops = [];
        if (changed && !containers)
        {
            foreach (var person in people.Ids) stops.Add(new StopWorkspace(WorkspaceKey.ForPerson(person, agent.Id)));
            foreach (var room in rooms.Rooms.Where(r => !r.Agents.Any(a => a != agent.Id && rooms.Ticked.Contains(a))))
                stops.Add(new StopWorkspace(WorkspaceKey.ForRoom(room.Id)));
        }
        return (Storage.Store(agent), changed
            ? Storage.Insert(AgentAudit.Of(agent.OrgId, agent.Id, containers ? AgentAuditKind.ContainersOn : AgentAuditKind.ContainersOff, caller.Id, clock.GetUtcNow()))
            : Storage.Nothing<AgentAudit>(), stops);
    }
}
