using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Subagents;

/// <summary>Lifecycle state of an isolated subagent run. Stored as integer by Marten; new values go at the end.</summary>
public enum SubagentStatus
{
    Queued = 0,
    Running = 1,
    WaitingOnChild = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5,
    Paused = 6,
}

/// <summary>Model tier requested for an isolated subagent run. Stored as integer by Marten; new values go at the end.</summary>
public enum SubagentModelTier
{
    Primary = 0,
    Escalation = 1,
}

/// <summary>One tool call executed inside an isolated subagent step.</summary>
public sealed class SubagentCall
{
    public string CallId { get; set; } = "";
    public string Tool { get; set; } = "";
    public string ArgumentsJson { get; set; } = "";
    public Meshstead.Tools.ToolOutcome Outcome { get; set; }
    public string Content { get; set; } = "";
    public string Scope { get; set; } = "";
    public bool Truncated { get; set; }
    public bool Withheld { get; set; }
    public Guid? SpawnedChildRunId { get; set; }
    public string? ContentId { get; set; }
    public int? ContentLength { get; set; }
    public int? CutAtChars { get; set; }
}

/// <summary>
/// One LLM decision + tool execution round inside a <see cref="SubagentRun"/>, stored as its own
/// Marten document keyed by <see cref="IdFor"/> so step commits do not rewrite prior steps (O(1) per step).
/// Read only through <see cref="Meshstead.Rooms.ThreadActivityReader"/>.
/// </summary>
public sealed class SubagentStepRecord
{
    public string Id { get; set; } = "";
    public Guid RunId { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ParentThreadId { get; set; }
    public int Step { get; set; }
    public string? AssistantText { get; set; }
    public string? Reasoning { get; set; }
    public List<SubagentCall> Calls { get; set; } = [];
    public TokenUsage? Usage { get; set; }
    public DateTimeOffset At { get; set; }

    public static string IdFor(Guid runId, int step) => $"{runId:N}:{step}";
}

/// <summary>
/// Phase-1 checkpoint of an in-flight <see cref="SubagentRun"/> step: persisted immediately after the LLM
/// returns tool calls so redelivery or resume skips the LLM call and any already-completed tool calls.
/// </summary>
public sealed class SubagentPendingStep
{
    public int Step { get; set; }
    public string? AssistantText { get; set; }
    public string? Reasoning { get; set; }
    public TokenUsage? Usage { get; set; }
    public List<SubagentCall> RequestedCalls { get; set; } = [];
    public List<SubagentCall> CompletedCalls { get; set; } = [];
    public bool CutOff { get; set; }
    public DateTimeOffset DecidedAt { get; set; }
}

/// <summary>
/// Isolated child turn spawned by <c>delegate_task</c>. Has clean context (no parent thread history),
/// intersected toolsets, recursion depth guard, and configurable step budget.
/// </summary>
public sealed class SubagentRun
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ParentThreadId { get; set; }
    public Guid ParentTurnId { get; set; }
    public string ParentAgentId { get; set; } = "";
    public Guid? ParentSubagentRunId { get; set; }
    public string? ParentSubagentCallId { get; set; }
    public Guid SpeakerId { get; set; }
    public List<Guid> Audience { get; set; } = [];
    public List<Initiator> InitiatedBy { get; set; } = [];
    public string TargetAgentId { get; set; } = "";
    public int Depth { get; set; } = 1;
    public int MaxDepth { get; set; } = SubagentSettings.DefaultMaxDepth;
    public int MaxSteps { get; set; } = SubagentSettings.DefaultStepBudget;
    public int Step { get; set; }
    public List<string> AllowedTools { get; set; } = [];
    public string TaskPrompt { get; set; } = "";
    public string? ContextSummary { get; set; }
    public SubagentStatus Status { get; set; } = SubagentStatus.Queued;
    public List<Guid> PendingChildRunIds { get; set; } = [];
    public string? ResultSummary { get; set; }
    public string? FailureReason { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public bool CompletionInjected { get; set; }
    public string? WorkspaceKeyOverride { get; set; }
    public Guid? BoardCardId { get; set; }
    /// <summary>
    /// Deterministic SHA-256 group key shared by sibling <see cref="SubagentRun"/> instances
    /// spawned from the same parent turn with identical target agent, sorted toolset, and shared context.
    /// </summary>
    public string? SharedPrefixGroupId { get; set; }
    /// <summary>Zero-based deterministic index of this sibling within its <see cref="SharedPrefixGroupId"/>.</summary>
    public int SiblingIndex { get; set; }

    public SubagentPendingStep? PendingStep { get; set; }
    public Guid? LeaseId { get; set; }
    public int ProviderEntry { get; set; }
    /// <summary>
    /// Requested model tier for this subagent run (<see cref="SubagentModelTier.Primary"/> by default).
    /// When <see cref="SubagentModelTier.Escalation"/> is requested, the runner uses the target agent's
    /// <see cref="AgentDefinition.EscalationModel"/> if configured, otherwise falls back cleanly to primary.
    /// </summary>
    public SubagentModelTier ModelTier { get; set; } = SubagentModelTier.Primary;
    public int ResumeCount { get; set; }
    public int AutoResumeCount { get; set; }
    public DateTimeOffset? LastCheckpointAt { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public string? RetryReason { get; set; }
    public DateTimeOffset? ActiveWindowStartedAt { get; set; }
    public TimeSpan ActiveElapsed { get; set; }
    public SubagentGitStatus? Git { get; set; }

    public bool CanResume => Status is SubagentStatus.Paused or SubagentStatus.Failed;
}

/// <summary>
/// Git worktree metadata and live branch/PR status for a <see cref="SubagentRun"/> running in an isolated worktree.
/// </summary>
public sealed class SubagentGitStatus
{
    public string Branch { get; set; } = "";
    public string BaseBranch { get; set; } = "";
    public string WorktreePath { get; set; } = "";
    public int CommitsAhead { get; set; }
    public int DirtyFiles { get; set; }
    public string? PrUrl { get; set; }
    public int? PrNumber { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Manages per-run Git worktrees (<c>.meshstead/worktrees/&lt;runId&gt;</c>) for isolated subagent runs.
/// </summary>
public interface ISubagentWorktreeManager
{
    public const int ProbeIntervalSteps = 3;

    Task<(bool Ok, string? Error)> EnsureWorktreeAsync(TurnContext ctx, SubagentRun run, CancellationToken ct);
    Task ProbeStatusAsync(TurnContext ctx, SubagentRun run, IReadOnlyList<SubagentStepRecord> steps, IReadOnlySet<PersonId>? audience, OrgSnapshot? orgSnapshot, CancellationToken ct);
    Task CleanupIfCleanAsync(TurnContext ctx, SubagentRun run, CancellationToken ct);
}
