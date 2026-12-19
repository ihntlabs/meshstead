using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Web.Devices;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class ListAgentsEndpoint
{
    /// <summary>
    /// The org's agents, by name: an admin sees each one's settings, anyone else its id and name. The caller is the caller
    /// middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    [WolverineGet("/api/agents")]
    public static async Task<IReadOnlyList<AgentView>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        NodeConnectionRegistry registry,
        CancellationToken ct)
    {
        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null)
            .OrderBy(a => a.DisplayName)
            .ToListAsync(ct);
        var admin = caller.Role == OrgRole.Admin;
        var callerGroupIds = admin
            ? (IReadOnlySet<Guid>)new HashSet<Guid>()
            : await RoomRules.CallerGroupIdsAsync(session, caller.OrgId, caller.Id, ct);
        return agents
            .Where(a => GroupAccess.CanAccessAgent(a, caller.Id, caller.Role, callerGroupIds))
            .Select(a =>
            {
                ExternalAgentView? external = null;
                if (a.External is { } ext)
                {
                    var snap = a.OwnerPersonId is not null
                        ? registry.GetWorkspaceSnapshot(ext.DeviceId)
                        : registry.GetWorkspaceHostSnapshot(ext.DeviceId);
                    external = new ExternalAgentView(
                        ext.DeviceId,
                        ext.DeviceName,
                        ext.AcpAgentSlug,
                        ext.PresetKind,
                        snap?.Online ?? false,
                        registry.IsPaused(ext.DeviceId),
                        ext.DefaultWorkspaceRootAlias);
                }
                var runtime = a.Runtime.ToString();
                var a2aView = a.A2a is { } a2aCfg
                    ? (admin ? A2aAgentView.From(a2aCfg) : A2aAgentView.ForMember(a2aCfg))
                    : null;
                return admin
                    ? new AgentView(a.Id, a.DisplayName, a.Soul, a.Provider, a.Model, a.Tools, a.ContextWindow, a.CommandSeconds, string.IsNullOrEmpty(a.Role) ? null : a.Role, a.MachineContainers, !a.SkillReviewOff, !a.MemoryLearningOff, [.. a.Fallbacks], string.IsNullOrEmpty(a.TtsVoice) ? null : a.TtsVoice, [.. a.GroupIds], [.. a.KnowledgeCollectionIds], a.MemoryScope, a.ExcludePrivateChatsFromSharedMemory, a.DefaultReasoningEffort, a.ModelRouting, a.EscalationModel, a.EscalationModel is not null, a.EscalationModel?.Model, runtime, a.IsPersonalExternal, external, a2aView)
                    : new AgentView(a.Id, a.DisplayName, MemoryScope: a.MemoryScope, ExcludePrivateChatsFromSharedMemory: a.MemoryScope == AgentMemoryScope.Shared ? a.ExcludePrivateChatsFromSharedMemory : null, DefaultReasoningEffort: a.DefaultReasoningEffort, HasEscalationModel: a.EscalationModel is not null, EscalationModelLabel: a.EscalationModel?.Model, Runtime: runtime, IsPersonalExternal: a.IsPersonalExternal, External: external, A2a: a2aView);
            })
            .ToList();
    }
}
