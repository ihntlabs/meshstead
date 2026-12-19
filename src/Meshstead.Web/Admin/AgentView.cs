using System.Text.Json.Serialization;
using Meshstead.Agents;

namespace Meshstead.Web.Admin;

public sealed record ExternalAgentView(
    Guid DeviceId,
    string DeviceName,
    string AcpAgentSlug,
    string PresetKind,
    bool DeviceOnline,
    bool DevicePaused,
    string? DefaultWorkspaceRootAlias);

public sealed record A2aSkillView(
    string Id,
    string Name,
    string? Description = null);

public sealed record A2aAgentView(
    string BaseUrl,
    string RpcEndpointUrl,
    string AgentCardUrl,
    bool AllowInternalNetwork,
    bool AllowSelfHost,
    string AuthScheme,
    string? AuthHeaderName,
    bool HasAuthToken,
    bool StreamingSupported,
    IReadOnlyList<A2aSkillView> Skills,
    DateTimeOffset LastDiscoveredAt)
{
    public static A2aAgentView From(A2aAgentConfig c) =>
        new(
            c.BaseUrl,
            c.RpcEndpointUrl,
            c.AgentCardUrl,
            c.AllowInternalNetwork,
            c.AllowSelfHost,
            c.AuthScheme,
            c.AuthHeaderName,
            HasAuthToken: c.SecretBlobId is not null,
            c.CachedStreamingSupported,
            [.. c.CachedSkills.Select(s => new A2aSkillView(s.Id, s.Name, s.Description))],
            c.LastDiscoveredAt);

    /// <summary>Member-facing projection masking admin-only auth and network-policy metadata.</summary>
    public static A2aAgentView ForMember(A2aAgentConfig c) =>
        new(
            c.BaseUrl,
            c.RpcEndpointUrl,
            c.AgentCardUrl,
            AllowInternalNetwork: false,
            AllowSelfHost: false,
            AuthScheme: A2aAuthSchemes.None,
            AuthHeaderName: null,
            HasAuthToken: false,
            c.CachedStreamingSupported,
            [.. c.CachedSkills.Select(s => new A2aSkillView(s.Id, s.Name, s.Description))],
            c.LastDiscoveredAt);
}

/// <summary>
/// Members see id and name; admins also see soul, provider, model, the tool list, the context window, the command
/// time, the role, whether it may run containers inside its machine (<c>containers</c>) and whether it reviews its quiet chats to improve
/// its skills (<c>skillReview</c>), both always there for an admin, as is <c>fallbacks</c> (the backup models, empty when none). An admin's view
/// leaves <c>contextWindow</c>, <c>commandSeconds</c> and <c>role</c> out when none is set.
/// </summary>
public sealed record AgentView(
    string Id,
    string DisplayName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Soul = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provider = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Tools = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ContextWindow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CommandSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Role = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Containers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SkillReview = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Learns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ProviderChoice>? Fallbacks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TtsVoice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? GroupIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? KnowledgeCollectionIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentMemoryScope? MemoryScope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ExcludePrivateChatsFromSharedMemory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReasoningEffort? DefaultReasoningEffort = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ModelRoutingPolicy? ModelRouting = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProviderChoice? EscalationModel = null,
    bool HasEscalationModel = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EscalationModelLabel = null,
    string Runtime = "Native",
    bool IsPersonalExternal = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExternalAgentView? External = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] A2aAgentView? A2a = null);
