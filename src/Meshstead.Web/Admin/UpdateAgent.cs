using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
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
    List<ProviderChoice>? Fallbacks = null, string? TtsVoice = null, List<Guid>? GroupIds = null, List<Guid>? KnowledgeCollectionIds = null,
    AgentMemoryScope? MemoryScope = null, bool? ExcludePrivateChatsFromSharedMemory = null,
    ReasoningEffort? DefaultReasoningEffort = null, ModelRoutingPolicy? ModelRouting = null,
    ProviderChoice? EscalationModel = null, bool ClearEscalationModel = false);

/// <summary>The ids of everyone in the agent's org: whose own workspaces with the agent an untick stops (<see cref="UpdateAgentEndpoint.Put"/>).</summary>
public sealed record AgentOrgPeople(IReadOnlyList<Guid> Ids);

/// <summary>
/// The shared rooms of the agent's org that list the agent: which per-agent room machines an untick stops (<see cref="UpdateAgentEndpoint.Put"/>).
/// </summary>
public sealed record AgentRooms(IReadOnlyList<Guid> RoomIds, IReadOnlyList<Room>? PrivateRooms = null);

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
    /// untick stops, and the org's shared rooms that list the agent (<see cref="AgentRooms"/>), whose machines for this agent an untick stops.
    /// </summary>
    // Idiom deviation: the agent is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence): another org's agent must be
    // the same 404 as a missing one, which [Entity] alone cannot tell; this is the org check AdminPauseJobEndpoint.LoadAsync makes.
    public static async Task<(ProblemDetails, AgentDefinition?, AgentOrgPeople?, AgentRooms?)> LoadAsync(string id, [NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        if (agent is null || agent.OrgId != caller.OrgId) return (Refusals.NotFound(), null, null, null);
        if (agent.OwnerPersonId is { } owner && owner != caller.Id) return (Refusals.NotFound(), null, null, null);
        var batch = session.CreateBatchQuery();
        var peopleRead = batch.Query<Person>().Where(p => p.OrgId == agent.OrgId).Select(p => p.Id).ToList();
        var roomIdsRead = batch.Query<Room>().Where(r => r.OrgId == agent.OrgId && r.Kind == RoomKind.Shared && r.Agents.Contains(agent.Id)).Select(r => r.Id).ToList();
        var privateRoomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == agent.OrgId && r.Kind == RoomKind.Private && r.DeletingAt == null && r.Agents.Contains(agent.Id))
            .ToList();
        await batch.Execute(ct);
        return (WolverineContinue.NoProblems, agent, new AgentOrgPeople([.. await peopleRead]), new AgentRooms([.. await roomIdsRead], [.. await privateRoomsRead]));
    }

    /// <summary>
    /// The agent rules (a 400 with their sentence), then, only when this turns containers on (off before, true now), the sandbox: one that
    /// cannot be reached, is older than protocol 3, or whose image has no containers is a 409 with the sentence that says so. Turning them
    /// off, or saving an agent that has them on already, never asks the sandbox, so an admin can always untick and edit.
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(UpdateAgent cmd, [NotBody] AgentDefinition agent, IAgentChatClientFactory providers,
        IToolCatalog catalog, Meshstead.Tools.Mcp.McpServerStore mcpServers, ISandboxClient sandbox, IQuerySession session, KnowledgeStore knowledge, CancellationToken ct)
    {
        if (agent.Runtime is AgentRuntimeKind.ExternalAcp or AgentRuntimeKind.ExternalA2a)
        {
            var providerChanged = !string.Equals(cmd.Provider?.Trim(), agent.Provider, StringComparison.OrdinalIgnoreCase);
            var modelChanged = !string.Equals(cmd.Model?.Trim(), agent.Model, StringComparison.Ordinal);
            var toolsChanged = cmd.Tools is not null && !AgentRules.StoredTools(cmd.Tools).SequenceEqual(agent.Tools, StringComparer.Ordinal);
            var fallbacksChanged = cmd.Fallbacks is { Count: > 0 };
            var routingChanged = cmd.ModelRouting is { Enabled: true };
            var escalationChanged = cmd.EscalationModel is not null || cmd.ClearEscalationModel;
            if (providerChanged || modelChanged || toolsChanged || fallbacksChanged || routingChanged || escalationChanged
                || cmd.ContextWindow is not null || cmd.CommandSeconds is not null || cmd.Containers == true
                || cmd.SkillReview == true || cmd.Learns == true)
            {
                var label = agent.Runtime == AgentRuntimeKind.ExternalA2a
                    ? "External HTTP A2A peer agents are managed via the A2A peer settings; their runtime, provider, model, routing, and tools cannot be changed here."
                    : "Bridged external ACP agents are managed by meshstead-node; their runtime, provider, model, routing, and tools cannot be changed here.";
                return Refusals.BadRequest(label);
            }
            if (string.IsNullOrWhiteSpace(cmd.DisplayName) || cmd.DisplayName.Trim().Length > AgentDefinition.MaxNameLength)
                return Refusals.BadRequest($"Agent name is required (up to {AgentDefinition.MaxNameLength} characters).");
            if (cmd.Role is { } role && role.Trim().Length > AgentDefinition.MaxRoleLength)
                return Refusals.BadRequest($"Role must be at most {AgentDefinition.MaxRoleLength} characters.");
            if (cmd.TtsVoice is { } extTv && extTv.Trim().Length > AgentDefinition.MaxTtsVoiceLength)
                return Refusals.BadRequest($"Voice override must be at most {AgentDefinition.MaxTtsVoiceLength} characters.");
            return WolverineContinue.NoProblems;
        }

        var extraTools = (await mcpServers.ListAsync(new OrgId(agent.OrgId), ct))
            .SelectMany(s => s.Tools.Select(t => t.ToolName))
            .ToHashSet(StringComparer.Ordinal);
        var effectiveFallbacks = cmd.Fallbacks ?? agent.Fallbacks;
        var effectiveEscalation = cmd.ClearEscalationModel
            ? null
            : cmd.EscalationModel is not null
                ? AgentRules.StoredEscalationModel(cmd.EscalationModel)
                : agent.EscalationModel;
        var effectiveRouting = cmd.ModelRouting is null ? agent.ModelRouting : ModelRoutingPolicy.Normalize(cmd.ModelRouting);
        return await AgentRules.CheckAsync(cmd.DisplayName, cmd.Soul, cmd.Role, cmd.Provider, cmd.Model, providers, cmd.Tools, cmd.ContextWindow, cmd.CommandSeconds, catalog, ct, extraTools)
            ?? await AgentRules.CheckModelAsync(cmd.Provider, cmd.Model, providers, ct)
            ?? await AgentRules.CheckFallbacksAsync(cmd.Provider, cmd.Model, effectiveFallbacks, providers, ct)
            ?? await AgentRules.CheckEscalationModelAsync(cmd.Provider, cmd.Model, effectiveEscalation, providers, ct)
            ?? AgentRules.CheckModelRouting(effectiveRouting, effectiveEscalation)
            ?? (cmd.TtsVoice is { } tv && tv.Trim().Length > AgentDefinition.MaxTtsVoiceLength
                ? Refusals.BadRequest($"Voice override must be at most {AgentDefinition.MaxTtsVoiceLength} characters.")
                : null)
            ?? (cmd.MemoryScope is { } ms && !Enum.IsDefined(ms)
                ? Refusals.BadRequest("MemoryScope must be Conversation or Shared.")
                : null)
            ?? (cmd.DefaultReasoningEffort is { } effort && !Enum.IsDefined(effort)
                ? Refusals.BadRequest("DefaultReasoningEffort must be Low, Medium, or High.")
                : null)
            ?? (cmd.GroupIds is { Count: > 0 } groupIds && await RoomRules.CheckGroupsAsync(session, agent.OrgId, groupIds, ct) is { } groupProblem
                ? Refusals.BadRequest(groupProblem)
                : null)
            ?? (cmd.KnowledgeCollectionIds is { Count: > 0 } kcIds && !(await knowledge.ListAllCollectionsInOrgAsync(agent.OrgId, ct)).Select(c => c.Id).ToHashSet().IsSupersetOf(kcIds)
                ? Refusals.BadRequest("One or more knowledge collections were not found in this organization.")
                : null)
            ?? (cmd.Containers == true && !agent.MachineContainers ? await ContainersRefusalAsync(sandbox, ct) : null)
            ?? WolverineContinue.NoProblems;
    }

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
    /// that commit (the outbox), one <see cref="StopWorkspace"/> for each person's own workspace with the agent, and one for this
    /// agent's workspace in each shared room that lists it: the sandbox removes each machine, which ends what runs in it at once, as
    /// turning workspace network off cuts its connections. The stop's request already carries the new <c>n=0</c> (the core sends the
    /// stored flag on every request, <see cref="MartenMachineFlags"/>), and the next command makes a machine with the normal seal. A stop
    /// the sandbox does not answer is not retried (<see cref="StopWorkspaceHandler"/>): that machine is replaced at its next command, and a
    /// restart of the sandbox stops every machine anyway. Turning them on sends nothing. Admin only. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/agents/{id}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, IStorageAction<AgentAudit>, OutgoingMessages) Put(UpdateAgent cmd, [NotBody] AgentDefinition agent,
        [NotBody] AgentOrgPeople people, [NotBody] AgentRooms rooms, [NotBody] Person caller, TimeProvider clock)
    {
        var nextDisplayName = cmd.DisplayName.Trim();
        var renamed = !string.Equals(agent.DisplayName, nextDisplayName, StringComparison.Ordinal);
        agent.DisplayName = nextDisplayName;
        agent.Soul = cmd.Soul ?? "";
        agent.Role = cmd.Role?.Trim() ?? "";
        if (cmd.TtsVoice is not null) agent.TtsVoice = string.IsNullOrWhiteSpace(cmd.TtsVoice) ? null : cmd.TtsVoice.Trim();
        if (cmd.SkillReview is { } review) agent.SkillReviewOff = !review;
        if (cmd.Learns is { } learns) agent.MemoryLearningOff = !learns;

        var changed = false;
        var escalationChanged = false;
        var containers = agent.MachineContainers;
        if (agent.Runtime is not (AgentRuntimeKind.ExternalAcp or AgentRuntimeKind.ExternalA2a))
        {
            agent.Provider = cmd.Provider;
            agent.Model = cmd.Model.Trim();
            agent.Tools = AgentRules.StoredTools(cmd.Tools);
            if (cmd.Fallbacks is not null) agent.Fallbacks = AgentRules.StoredFallbacks(cmd.Fallbacks);
            if (cmd.GroupIds is not null) agent.GroupIds = cmd.GroupIds.Distinct().ToList();
            if (cmd.KnowledgeCollectionIds is not null) agent.KnowledgeCollectionIds = cmd.KnowledgeCollectionIds.Distinct().ToList();
            agent.ContextWindow = cmd.ContextWindow;
            agent.CommandSeconds = cmd.CommandSeconds;
            if (cmd.MemoryScope is { } memoryScope) agent.MemoryScope = memoryScope;
            if (cmd.ExcludePrivateChatsFromSharedMemory is { } excludePrivate) agent.ExcludePrivateChatsFromSharedMemory = excludePrivate;
            agent.DefaultReasoningEffort = cmd.DefaultReasoningEffort;
            if (cmd.ModelRouting is not null) agent.ModelRouting = ModelRoutingPolicy.Normalize(cmd.ModelRouting);
            var previousEscalation = agent.EscalationModel;
            if (cmd.ClearEscalationModel) agent.EscalationModel = null;
            else if (cmd.EscalationModel is not null) agent.EscalationModel = AgentRules.StoredEscalationModel(cmd.EscalationModel);
            escalationChanged = !SameChoice(previousEscalation, agent.EscalationModel);
            containers = cmd.Containers ?? agent.MachineContainers;
            changed = containers != agent.MachineContainers;
            agent.MachineContainers = containers;
        }
        OutgoingMessages stops = [];
        if (changed && !containers)
        {
            foreach (var person in people.Ids) stops.Add(new StopWorkspace(WorkspaceKey.ForPerson(person, agent.Id)));
            foreach (var roomId in rooms.RoomIds) stops.Add(new StopWorkspace(WorkspaceKey.ForRoom(roomId)));
        }
        List<IMartenOp> ops = [MartenOps.Store(agent)];
        var now = clock.GetUtcNow();
        if (escalationChanged)
            ops.Add(MartenOps.Insert(AgentAudit.Of(agent.OrgId, agent.Id, AgentAuditKind.Updated, caller.Id, now)));
        if (renamed && rooms.PrivateRooms is { Count: > 0 } privateRooms)
        {
            foreach (var room in privateRooms)
            {
                if (string.Equals(room.Name, nextDisplayName, StringComparison.Ordinal)) continue;
                room.Name = nextDisplayName;
                ops.Add(MartenOps.Update(room));
                stops.Add(LifecycleNotice.RoomChanged(room, room.People));
            }
        }
        return (ops, changed
            ? Storage.Insert(AgentAudit.Of(agent.OrgId, agent.Id, containers ? AgentAuditKind.ContainersOn : AgentAuditKind.ContainersOff, caller.Id, now))
            : Storage.Nothing<AgentAudit>(), stops);
    }

    private static bool SameChoice(ProviderChoice? a, ProviderChoice? b) =>
        (a is null && b is null)
        || (a is not null && b is not null
            && string.Equals(a.Provider, b.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Model, b.Model, StringComparison.Ordinal));
}
