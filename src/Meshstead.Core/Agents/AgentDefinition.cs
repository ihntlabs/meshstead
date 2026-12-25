using System.Text.Json.Serialization;
using Meshstead.Tools;

namespace Meshstead.Agents;

/// <summary>How an agent scopes memories it saves or learns.</summary>
public enum AgentMemoryScope
{
    Conversation = 0,
    Shared = 1,
}

/// <summary>
/// Requested thinking / reasoning depth for a model call. Null means <c>Auto</c> (defer to the provider/model default).
/// </summary>
public enum ReasoningEffort
{
    Low = 1,
    Medium = 2,
    High = 3,
}

/// <summary>How an agent executes its turns.</summary>
public enum AgentRuntimeKind
{
    Native = 0,
    ExternalAcp = 1,
    ExternalA2a = 2,
}

/// <summary>Summary of a skill advertised by an external A2A peer's Agent Card.</summary>
public sealed record A2aSkillSummary(string Id, string Name, string? Description = null);

/// <summary>
/// Configuration and cached Agent Card metadata for an <see cref="AgentRuntimeKind.ExternalA2a"/> peer agent.
/// Auth credentials are never stored here; they are sealed in <c>SecretBlob</c> and referenced by <see cref="SecretBlobId"/>.
/// </summary>
public sealed record A2aAgentConfig(
    string BaseUrl,
    string RpcEndpointUrl,
    string AgentCardUrl,
    bool AllowInternalNetwork,
    bool AllowSelfHost,
    List<string> PinnedAddresses,
    Guid? SecretBlobId,
    string AuthScheme,
    string? AuthHeaderName,
    string CachedCardName,
    string? CachedCardDescription,
    string? CachedProtocolVersion,
    bool CachedStreamingSupported,
    List<A2aSkillSummary> CachedSkills,
    DateTimeOffset LastDiscoveredAt);

/// <summary>Metadata linking an <see cref="AgentRuntimeKind.ExternalAcp"/> agent to a paired <c>meshstead-node</c> device.</summary>
public sealed record ExternalAgentConfig(
    Guid DeviceId,
    string DeviceName,
    string AcpAgentSlug,
    string PresetKind,
    string? DefaultWorkspaceRootAlias = null,
    List<string>? LoopbackMcpTools = null,
    bool EnableLoopbackMcp = true);

/// <summary>A persona. The id is its <see cref="AgentId"/> slug. Never holds credentials.</summary>
public sealed class AgentDefinition
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public string DisplayName { get; set; } = "";
    /// <summary>The persona file (SOUL.md), as markdown.</summary>
    public string Soul { get; set; } = "";
    /// <summary>The name of a provider under <c>Meshstead:Providers</c>.</summary>
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>
    /// The names of the tools this agent may call, distinct and in ordinal order. Empty until an admin ticks some:
    /// an agent has no tools by default. Agents stored before tool lists existed load with an empty list.
    /// </summary>
    public List<string> Tools { get; set; } = [];
    /// <summary>How many tokens of conversation the agent is given, or null to use the default.</summary>
    public int? ContextWindow { get; set; }
    /// <summary>
    /// The longest one command may run for this agent, in seconds (30–600), or null for
    /// <see cref="DefaultCommandSeconds"/>. Agents stored before it existed load with none.
    /// </summary>
    public int? CommandSeconds { get; set; }

    /// <summary>What this agent is for, in one line an admin wrote. Other agents in a shared room are told it. Never the soul.
    /// Stored trimmed; agents stored before roles existed load with none.</summary>
    public string Role { get; set; } = "";

    /// <summary>Optional TTS voice ID override for this agent (e.g. <c>en-US-AndrewNeural</c> or an ElevenLabs voice ID).</summary>
    public string? TtsVoice { get; set; }

    /// <summary>When this agent was archived by an admin, or null if active.</summary>
    public DateTimeOffset? ArchivedAt { get; set; }

    /// <summary>Whether this agent does not review its conversations to improve its skills. Off (reviewing) unless an admin turns it off.</summary>
    public bool SkillReviewOff { get; set; }

    /// <summary>Whether this agent does not learn facts from quiet conversations. Off (learning) unless an admin turns it off.</summary>
    public bool MemoryLearningOff { get; set; }

    /// <summary>
    /// Whether this agent may run containers inside its machine (its own workspace). Off unless an admin ticks it (<c>PUT /api/agents/{id}</c>,
    /// with an <see cref="AgentAudit"/> row per change); agents stored before it existed load with it off. The core sends it to the sandbox
    /// on every request for the agent's workspace, from this field alone: nothing the agent says changes it.
    /// </summary>
    public bool MachineContainers { get; set; }

    /// <summary>
    /// Backup providers and models, in order: the agent moves to the next when the one before it is down or unusable.
    /// At most <see cref="MaxFallbacks"/>; empty by default, and agents stored before it existed load with none.
    /// </summary>
    public List<ProviderChoice> Fallbacks { get; set; } = [];

    /// <summary>
    /// Group ids that restrict who can see and use this agent. Empty means org-wide (available to everyone in the org);
    /// non-empty means restricted to members of at least one listed group, plus Org Admins.
    /// </summary>
    public List<Guid> GroupIds { get; set; } = [];

    /// <summary>
    /// Knowledge collection ids that this agent is explicitly linked to (in addition to org-wide or group-scoped visibility).
    /// </summary>
    public List<Guid> KnowledgeCollectionIds { get; set; } = [];

    /// <summary>Whether memories saved or learned by this agent are scoped to the conversation or shared across everyone who can use the agent.</summary>
    public AgentMemoryScope MemoryScope { get; set; } = AgentMemoryScope.Conversation;

    /// <summary>When <see cref="MemoryScope"/> is <see cref="AgentMemoryScope.Shared"/>, keeps private 1:1 chats from writing into the agent's shared memory.</summary>
    public bool ExcludePrivateChatsFromSharedMemory { get; set; }

    /// <summary>
    /// Default reasoning / thinking effort for this agent, or null for Auto (provider/model default).
    /// Agents stored before this field existed load with null.
    /// </summary>
    public ReasoningEffort? DefaultReasoningEffort { get; set; }

    /// <summary>
    /// Dedicated stronger provider and model to escalate to when verification-gated model routing or manual
    /// "retry with stronger model" fires. Kept separate from <see cref="Fallbacks"/> (outage backups).
    /// Null means no escalation model is configured; agents stored before it existed load with null.
    /// </summary>
    public ProviderChoice? EscalationModel { get; set; }

    /// <summary>
    /// Optional verification-gated local-first routing policy. Null means disabled (legacy agents load with null).
    /// </summary>
    public ModelRoutingPolicy? ModelRouting { get; set; }

    /// <summary>Execution runtime for this agent (<see cref="AgentRuntimeKind.Native"/> for legacy agents).</summary>
    public AgentRuntimeKind Runtime { get; set; } = AgentRuntimeKind.Native;

    /// <summary>Owner person id for personal agents (e.g. bridged ACP device agents). Null for shared/org agents.</summary>
    public Guid? OwnerPersonId { get; set; }

    /// <summary>Bridged ACP device metadata when <see cref="Runtime"/> is <see cref="AgentRuntimeKind.ExternalAcp"/>.</summary>
    public ExternalAgentConfig? External { get; set; }

    /// <summary>HTTP A2A v1.0 peer metadata when <see cref="Runtime"/> is <see cref="AgentRuntimeKind.ExternalA2a"/>.</summary>
    public A2aAgentConfig? A2a { get; set; }

    /// <summary>True for personal bridged external CLI agents owned by a single person.</summary>
    [JsonIgnore]
    public bool IsPersonalExternal => Runtime == AgentRuntimeKind.ExternalAcp && OwnerPersonId is not null;

    [JsonIgnore]
    public ModelRoutingPolicy EffectiveModelRouting => ModelRouting ?? ModelRoutingPolicy.Disabled;

    /// <summary>The agent's own provider and model, then its backups: the order it tries them in.</summary>
    [JsonIgnore]
    public IReadOnlyList<ProviderChoice> Chain => [new(Provider, Model), .. Fallbacks];

    /// <summary>
    /// Projects this agent onto its <see cref="EscalationModel"/> with outage <see cref="Fallbacks"/> excluding that model
    /// so an escalated turn runs at chain index 0 (even when <see cref="Fallbacks"/> is empty) and fails over cleanly along
    /// outage backups without dropping back to the primary model. Returns <c>this</c> when no escalation model is configured.
    /// </summary>
    public AgentDefinition AsEscalated()
    {
        if (EscalationModel is not { } esc) return this;
        var copy = WithProviderChoice(esc);
        copy.Fallbacks = [.. Fallbacks.Where(f =>
            !(string.Equals(f.Provider, esc.Provider, StringComparison.OrdinalIgnoreCase)
              && string.Equals(f.Model, esc.Model, StringComparison.Ordinal)))];
        return copy;
    }

    /// <summary>
    /// This agent as it answers with entry <paramref name="entry"/> of its <see cref="Chain"/>: itself for entry 0, otherwise a copy
    /// with that entry's provider and model and no context window of its own (a window belongs to a provider and model). The copy is
    /// whole, so a property added later comes with it; its lists are its own.
    /// </summary>
    public AgentDefinition On(int entry)
    {
        if (entry == 0) return this;
        var choice = Chain[entry];
        return WithProviderChoice(choice);
    }

    /// <summary>
    /// A copy of this agent configured to call <paramref name="choice"/> instead of its primary provider and model,
    /// with <see cref="ContextWindow"/> cleared so the target model's own window applies.
    /// </summary>
    public AgentDefinition WithProviderChoice(ProviderChoice choice)
    {
        var copy = (AgentDefinition)MemberwiseClone();
        copy.Provider = choice.Provider;
        copy.Model = choice.Model;
        copy.ContextWindow = null;
        copy.Tools = [.. Tools];
        copy.Fallbacks = [.. Fallbacks];
        copy.GroupIds = [.. GroupIds];
        copy.KnowledgeCollectionIds = [.. KnowledgeCollectionIds];
        if (External is { } external)
        {
            copy.External = external with
            {
                LoopbackMcpTools = external.LoopbackMcpTools is null ? null : [.. external.LoopbackMcpTools],
            };
        }
        if (A2a is { } a2a)
        {
            copy.A2a = a2a with
            {
                PinnedAddresses = [.. a2a.PinnedAddresses],
                CachedSkills = [.. a2a.CachedSkills],
            };
        }
        return copy;
    }

    public const int MaxFallbacks = 2;
    public const int MaxRoleLength = 160;
    public const int MaxTtsVoiceLength = 128;
    /// <summary>The longest a display name may be: an agent's, and (as <c>Names.MaxLength</c> in the web project) a room's, a person's or an org's.</summary>
    public const int MaxNameLength = 100;
    public const int DefaultCommandSeconds = ToolLimits.DefaultCommandSeconds;
    public const int MinCommandSeconds = 30;
    public const int MaxCommandSeconds = 600;

    /// <summary>
    /// The budget of one call to <paramref name="tool"/>, decided once, when the step is decided, and stored on the
    /// call: for a long tool, the agent's command time plus <see cref="ToolLimits.CallOverheadSeconds"/>, capped at the tool's own
    /// timeout; null for every other tool, which runs under its own timeout.
    /// </summary>
    public int? BudgetSecondsFor(ToolDefinition tool) =>
        ToolLimits.IsLong(tool)
            ? (int)Math.Min((CommandSeconds ?? DefaultCommandSeconds) + ToolLimits.CallOverheadSeconds, Math.Floor(tool.Timeout.TotalSeconds))
            : null;
}
