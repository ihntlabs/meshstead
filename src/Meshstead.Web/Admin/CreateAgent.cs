using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Knowledge;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record CreateAgent(string Id, string DisplayName, string Soul, string Provider, string Model,
    List<string>? Tools = null, int? ContextWindow = null, int? CommandSeconds = null, string? Role = null, List<ProviderChoice>? Fallbacks = null, string? TtsVoice = null,
    List<Guid>? GroupIds = null, List<Guid>? KnowledgeCollectionIds = null,
    AgentMemoryScope? MemoryScope = null, bool? ExcludePrivateChatsFromSharedMemory = null,
    ReasoningEffort? DefaultReasoningEffort = null, ModelRoutingPolicy? ModelRouting = null, ProviderChoice? EscalationModel = null);

public sealed record AgentCreated(string Id) : CreationResponse("/api/agents/" + Id);

public static class CreateAgentEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(CreateAgent cmd, [NotBody] Person caller, IQuerySession session,
        IAgentChatClientFactory providers, IToolCatalog catalog, McpServerStore mcpServers, KnowledgeStore knowledge, CancellationToken ct)
    {
        if (!AgentId.IsValid(cmd.Id))
            return new ProblemDetails { Status = 400, Title = "An agent id is a lowercase slug: a letter, then 1-31 letters, digits or dashes." };
        var extraTools = (await mcpServers.ListAsync(new OrgId(caller.OrgId), ct))
            .SelectMany(s => s.Tools.Select(t => t.ToolName))
            .ToHashSet(StringComparer.Ordinal);
        if (await AgentRules.CheckAsync(cmd.DisplayName, cmd.Soul, cmd.Role, cmd.Provider, cmd.Model, providers, cmd.Tools, cmd.ContextWindow, cmd.CommandSeconds, catalog, ct, extraTools) is { } problem)
            return problem;
        if (await session.LoadAsync<AgentDefinition>(cmd.Id, ct) is not null)
            return new ProblemDetails { Status = 409, Title = $"An agent '{cmd.Id}' already exists." };
        if (await AgentRules.CheckModelAsync(cmd.Provider, cmd.Model, providers, ct) is { } wrongModel)
            return wrongModel;
        if (await AgentRules.CheckFallbacksAsync(cmd.Provider, cmd.Model, cmd.Fallbacks, providers, ct) is { } wrongBackup)
            return wrongBackup;
        if (await AgentRules.CheckEscalationModelAsync(cmd.Provider, cmd.Model, cmd.EscalationModel, providers, ct) is { } wrongEscalation)
            return wrongEscalation;
        var storedEscalation = AgentRules.StoredEscalationModel(cmd.EscalationModel);
        if (AgentRules.CheckModelRouting(cmd.ModelRouting, storedEscalation) is { } routingProblem)
            return routingProblem;
        if (cmd.TtsVoice is { } tv && tv.Trim().Length > AgentDefinition.MaxTtsVoiceLength)
            return new ProblemDetails { Status = 400, Title = $"Voice override must be at most {AgentDefinition.MaxTtsVoiceLength} characters." };
        if (cmd.MemoryScope is { } ms && !Enum.IsDefined(ms))
            return new ProblemDetails { Status = 400, Title = "MemoryScope must be Conversation or Shared." };
        if (cmd.DefaultReasoningEffort is { } effort && !Enum.IsDefined(effort))
            return new ProblemDetails { Status = 400, Title = "DefaultReasoningEffort must be Low, Medium, or High." };
        if (cmd.GroupIds is { Count: > 0 } groupIds && await RoomRules.CheckGroupsAsync(session, caller.OrgId, groupIds, ct) is { } groupProblem)
            return new ProblemDetails { Status = 400, Title = groupProblem };
        if (cmd.KnowledgeCollectionIds is { Count: > 0 } kcIds)
        {
            var orgCollections = await knowledge.ListAllCollectionsInOrgAsync(caller.OrgId, ct);
            var validIds = orgCollections.Select(c => c.Id).ToHashSet();
            if (kcIds.Any(id => !validIds.Contains(id)))
                return new ProblemDetails { Status = 400, Title = "One or more knowledge collections were not found in this organization." };
        }
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Adds an agent to the caller's org (the caller middleware's <c>[NotBody] Person caller</c>), inserted in the endpoint's one commit
    /// (<see cref="Storage.Insert{T}"/>). 201 with its location and <see cref="AgentCreated"/>.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/agents")]
    public static (AgentCreated, Insert<AgentDefinition>) Post(CreateAgent cmd, [NotBody] Person caller) =>
        (new AgentCreated(cmd.Id), Storage.Insert(new AgentDefinition
        {
            Id = cmd.Id,
            OrgId = caller.OrgId,
            DisplayName = cmd.DisplayName.Trim(),
            Soul = cmd.Soul ?? "",
            Provider = cmd.Provider,
            Model = cmd.Model.Trim(),
            Tools = AgentRules.StoredTools(cmd.Tools),
            ContextWindow = cmd.ContextWindow,
            CommandSeconds = cmd.CommandSeconds,
            Role = cmd.Role?.Trim() ?? "",
            TtsVoice = string.IsNullOrWhiteSpace(cmd.TtsVoice) ? null : cmd.TtsVoice.Trim(),
            Fallbacks = AgentRules.StoredFallbacks(cmd.Fallbacks),
            GroupIds = (cmd.GroupIds ?? []).Distinct().ToList(),
            KnowledgeCollectionIds = (cmd.KnowledgeCollectionIds ?? []).Distinct().ToList(),
            MemoryScope = cmd.MemoryScope ?? AgentMemoryScope.Conversation,
            ExcludePrivateChatsFromSharedMemory = cmd.ExcludePrivateChatsFromSharedMemory ?? false,
            DefaultReasoningEffort = cmd.DefaultReasoningEffort,
            ModelRouting = ModelRoutingPolicy.Normalize(cmd.ModelRouting),
            EscalationModel = AgentRules.StoredEscalationModel(cmd.EscalationModel),
        }));
}
