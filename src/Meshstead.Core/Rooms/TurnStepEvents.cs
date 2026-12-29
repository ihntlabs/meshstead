using Meshstead.Agents;
using Meshstead.Tools;

namespace Meshstead.Rooms;

/// <summary>An event in one step of a turn's loop; <see cref="TurnStepRecord"/> is keyed on turn and step.</summary>
public interface ITurnStepEvent : ITurnEvent
{
    /// <summary>The step, counted from 1: one model decision and the tool calls it asked for.</summary>
    int Step { get; }
}

/// <summary>What one model call used. A provider that does not report a count leaves it null.</summary>
public sealed record TokenUsage(
    string Provider,
    string Model,
    long? InputTokens,
    long? OutputTokens,
    long? CachedInputTokens,
    long? CacheCreationInputTokens = null,
    int? CacheTtlSeconds = null,
    string? CacheTier = null,
    ReasoningEffort? Effort = null);

/// <summary>
/// A tool call the model asked for in a step. <see cref="BudgetSeconds"/> is how long the call may take, decided once
/// when the step is decided and carried by every send of it: set for a long tool (the agent's command time plus 30 s,
/// capped at the tool's timeout), null for every other tool and for every call stored before budgets existed.
/// <see cref="MaxResultChars"/> is the most characters of its result the prompt may take (a share of the model's window), decided with the
/// step and copied by every send of the call, an approved one included; null for a call stored before it existed, which then has only
/// the tools module's own cap.
/// </summary>
public sealed record RequestedCall(string CallId, string Tool, string ArgumentsJson, int? BudgetSeconds = null, int? MaxResultChars = null);

/// <summary>
/// The model decided a step: some text, some tool calls, or both. A step with no calls is the turn's
/// last. <see cref="CallsEndBy"/>, for a step that sent calls, is when the last
/// of them must have ended: <see cref="At"/> plus the start window, the longest budget among them, and a margin. The
/// turn's lease runs at least that long (<c>TurnLease</c>). Null for a step without calls, and on every event written
/// before it existed.
/// <see cref="UnpostedText"/> is text an optional (listening) turn produced but did not post: beside a <c>stay_quiet</c>, or
/// beside the tool calls it made (the <c>send_message</c> text, or else the plain text), and on a step past the limit that
/// failed for want of an answer. It is kept so the data shows it, and it is never read back into a prompt, a projection or a
/// payload. An event written before it existed reads it as null.
/// <see cref="Reasoning"/> is what the model reasoned before a step that asked for tool calls, scrubbed of held secrets: it goes back to
/// the model on the same turn's later steps only, and is never shown, summarised or sent on another turn. Null for every other step,
/// for a provider that gives none, and on every event written before it existed.
/// <see cref="ReasoningItems"/> is the same for a provider that returns its reasoning encrypted (a ChatGPT account): each item with its
/// id, scrubbed summary and blob, and <see cref="Reasoning"/> is then null. <see cref="ReasoningSource"/> is the sign-in that produced
/// them (<c>"{provider}:{signIn}"</c>): they go back only to that same sign-in. Both null otherwise.
/// </summary>
public sealed record TurnStepDecided(
    Guid TurnId,
    int Step,
    Guid InReplyTo,
    string Agent,
    string? Text,
    List<RequestedCall> Calls,
    TokenUsage? Usage,
    DateTimeOffset At,
    DateTimeOffset? CallsEndBy = null,
    string? UnpostedText = null,
    string? Reasoning = null,
    List<ReasoningItem>? ReasoningItems = null,
    string? ReasoningSource = null,
    bool VerificationNudge = false,
    bool AdvisorInterjected = false,
    string? AdvisorGuidance = null,
    Guid? OrgId = null,
    Guid? PersonId = null) : ITurnStepEvent;

/// <summary>A provider call failed and will be tried again. It moves the turn's lease.</summary>
public sealed record TurnStepRetried(Guid TurnId, int Step, int Attempt, string Reason, DateTimeOffset At) : ITurnStepEvent;

/// <summary>
/// Historical heartbeat event that kept an active long-running turn's lease alive before heartbeats moved to
/// <see cref="TurnLeaseRecord"/>. Retained for stream deserialization and projection replay compatibility only.
/// </summary>
public sealed record TurnLeaseExtended(Guid TurnId, DateTimeOffset At) : ITurnEvent;

/// <summary>
/// The turn moved to entry <see cref="Entry"/> of its agent's chain (<see cref="AgentDefinition.Chain"/>) at step <see cref="Step"/>: the
/// provider and model it moved from failed for <see cref="Reason"/>, or were being passed over for it. The rest of the turn stays there
/// (<see cref="TurnRecord.ProviderEntry"/>). A turn's event, not a step's: no step record is made of it. It moves the turn's lease.
/// </summary>
public sealed record TurnProviderSwitched(Guid TurnId, int Step, int Entry, string FromProvider, string FromModel, FallbackReason Reason,
    DateTimeOffset At, bool Escalated = false) : ITurnEvent;

/// <summary>The turn's effective reasoning effort was resolved at step 1 (e.g. by the System-One classifier) and stays fixed for subsequent steps.</summary>
public sealed record TurnReasoningEffortResolved(Guid TurnId, Meshstead.Agents.ReasoningEffort Effort, DateTimeOffset At, bool AutoSelected = false) : ITurnEvent;

/// <summary>A tool call finished, however it ended: its content, and the visibility that content carries.</summary>
public sealed record ToolCallCompleted(
    Guid TurnId,
    int Step,
    string CallId,
    ToolOutcome Outcome,
    string Content,
    string Scope,
    bool Truncated,
    DateTimeOffset At,
    IReadOnlyList<StepImageRef>? Images = null,
    string? ContentId = null,
    int? ContentLength = null,
    int? CutAtChars = null) : ITurnStepEvent;

/// <summary>
/// A tool call needs a person's approval before it runs. <see cref="Owner"/> is the person who asked;
/// <see cref="Target"/> is the scope, as text, of what the call acts on, found by the tool from its own data.
/// <see cref="Audience"/> (who the turn spoke to when it asked) decides who may see the approval card.
/// <see cref="TurnKey"/>, <see cref="StandingKey"/> and <see cref="StandingLabel"/> are what "allow for this turn" and "always
/// allow" would cover (Task 18); null where the card does not offer them, and on every event written before they existed.
/// <see cref="TurnLabel"/> is the words for what "allow for this turn" covers; null on an event written before it existed,
/// whose card then does not offer the turn.
/// </summary>
public sealed record ApprovalRequested(
    Guid TurnId,
    int Step,
    string CallId,
    string Agent,
    string Tool,
    string ArgumentsJson,
    Guid Owner,
    string Target,
    List<Guid> Audience,
    string Reason,
    DateTimeOffset ExpiresAt,
    DateTimeOffset At,
    string? TurnKey = null,
    string? StandingKey = null,
    string? StandingLabel = null,
    string? TurnLabel = null) : ITurnStepEvent;

/// <summary>
/// An approval was answered, by a person or by time. <see cref="OnBehalfOf"/> is the owner when someone
/// else decided ("by admin for owner"). <see cref="Reason"/> is "granted", "denied", "expired", "owner-left", "room-archived" (its room was archived), "unchecked" (a grant of a call stored without
/// its keys checked, refused instead of run), or "sent-away" (a person sent a listening turn's agent away).
/// <see cref="CallsEndBy"/>, on a grant, is when the call it sends must have ended: <see cref="At"/> plus the start
/// window, the call's stored budget, and a margin. Null on a decline, and on every event written before it existed.
/// <see cref="Mode"/> is how far a grant reaches (<see cref="ApprovalModes"/>): a person's "once", "turn" or "always", or, for
/// a grant nobody pressed, "turn-allowance" or "standing-rule"; <see cref="Rule"/> names the standing rule (Task 19); for a command covered by one rule for each of its dangers, only the first, in key order. A grant
/// with <see cref="Mode"/> "turn" carries what it allows, from the approval it decides: <see cref="AllowTool"/>,
/// <see cref="AllowTarget"/> and <see cref="AllowKey"/> (its <c>TurnKey</c>). The turn's record keeps them as a
/// <see cref="TurnAllowance"/>. An event written before they existed reads as "once", with no rule and nothing allowed.
/// </summary>
public sealed record ApprovalDecided(
    Guid TurnId,
    int Step,
    string CallId,
    bool Granted,
    Guid? By,
    Guid? OnBehalfOf,
    string Reason,
    DateTimeOffset At,
    DateTimeOffset? CallsEndBy = null,
    string Mode = ApprovalModes.Once,
    Guid? Rule = null,
    string? AllowTool = null,
    string? AllowTarget = null,
    string? AllowKey = null) : ITurnStepEvent;

/// <summary>What <see cref="ApprovalDecided.Mode"/> holds.</summary>
public static class ApprovalModes
{
    /// <summary>This call only. Every decline, and every decision stored before modes existed.</summary>
    public const string Once = "once";
    /// <summary>This call, and the turn's later calls with the same tool, target and turn key.</summary>
    public const string Turn = "turn";
    /// <summary>This call, and a standing rule for later ones (Task 19).</summary>
    public const string Always = "always";
    /// <summary>Granted by nobody pressing anything: an allowance an earlier card of the same turn gave.</summary>
    public const string TurnAllowance = "turn-allowance";
    /// <summary>Granted by nobody pressing anything: a standing rule (Task 19).</summary>
    public const string StandingRule = "standing-rule";
    /// <summary>Granted by nobody pressing anything: the holder's active yolo mode (thread or job).</summary>
    public const string Yolo = "yolo";
}

/// <summary>Every open call waits on a person: the turn lets go of its thread until they answer.</summary>
public sealed record TurnParked(Guid TurnId, DateTimeOffset At) : ITurnEvent;

/// <summary>The approvals were answered: the turn takes its thread back.</summary>
public sealed record TurnResumed(Guid TurnId, DateTimeOffset At) : ITurnEvent;

/// <summary>Reference to a tool output archived during compaction so later turns can recall it via <c>artifact_read</c>.</summary>
public sealed record ArchivedToolOutputRef(string Tool, string ArtifactId, int Length);

/// <summary>
/// The thread's older history was summarised so the next prompt fits. The summary covers the thread up to
/// <see cref="UpToVersion"/>.
/// </summary>
public sealed record ThreadCompacted(
    Guid SummaryId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    Guid TurnId,
    string Agent,
    List<Guid> Audience,
    long UpToVersion,
    string Text,
    TokenUsage? Usage,
    DateTimeOffset At,
    List<ArchivedToolOutputRef>? ArchivedOutputs = null,
    List<ChecklistItem>? ActiveChecklist = null,
    Guid? PersonId = null) : ITurnEvent;

/// <summary>
/// A part a tool result carried into the chat (a file, say), appended straight after its <see cref="ToolCallCompleted"/>.
/// <see cref="PartId"/> names it; for a file it is the artifact id. <see cref="Summary"/> is what a reader that does not know
/// the kind or its version draws. <see cref="Scope"/> is the final
/// visibility of the result that carried it: a part is never wider than its result.
/// <para>Versioning under Marten:</para>
/// <list type="bullet">
/// <item>The stored name <c>turn_part_added</c> never changes. If this class is ever renamed, it is mapped with
/// <c>MapEventType&lt;T&gt;("turn_part_added")</c>.</item>
/// <item><see cref="DataJson"/> is a string, as <see cref="RequestedCall.ArgumentsJson"/> is: Marten never binds a payload to a
/// CLR type, so a kind's schema can change without an upcaster. Payloads are versioned by <see cref="Kind"/> and
/// <see cref="KindVersion"/>. A version, once shipped, is never edited; a change is a new version, and every version is kept.</item>
/// <item>The envelope changes only by adding nullable properties with defaults, the way
/// <see cref="TurnStepDecided.CallsEndBy"/> was added, or by removing a property nothing reads (old payloads still carry it;
/// the serializer ignores it). A breaking change would be
/// <c>MapEventTypeWithSchemaVersion&lt;TurnPartAddedV2&gt;(2)</c> with an upcaster registered under the explicit stored name.
/// None is planned.</item>
/// </list>
/// </summary>
public sealed record TurnPartAdded(
    Guid TurnId,
    int Step,
    string PartId,
    string Kind,
    int KindVersion,
    string? CallId,
    string Summary,
    string DataJson,
    string Scope,
    DateTimeOffset At) : ITurnStepEvent;

/// <summary>
/// The kinds of part a tool result can carry (<c>TurnPartAdded.Kind</c>), each with the version of its data. A kind's
/// version 1, once shipped, is never edited: a change is a new version beside it.
/// </summary>
public static class TurnPartKinds
{
    /// <summary>A file a tool shared into the chat; its data is <see cref="Meshstead.Artifacts.FilePartData"/>.</summary>
    public const string File = "file";

    /// <summary>The version of <see cref="File"/>'s data.</summary>
    public const int FileVersion = 1;

    /// <summary>A change <c>skill_manage</c> made to a skill (the in-turn notice); its data is <see cref="Meshstead.Skills.SkillChangePartData"/>.</summary>
    public const string SkillChange = "skill-change";

    /// <summary>The version of <see cref="SkillChange"/>'s data.</summary>
    public const int SkillChangeVersion = 1;

    /// <summary>A live preview card pointing at a workspace port; its data is <see cref="Meshstead.Artifacts.PreviewPartData"/>.</summary>
    public const string Preview = "preview";

    /// <summary>The version of <see cref="Preview"/>'s data.</summary>
    public const int PreviewVersion = 1;

    /// <summary>A clickable knowledge source citation; its data is <see cref="Meshstead.Knowledge.KnowledgeCitationPartData"/>.</summary>
    public const string KnowledgeCitation = "knowledge-citation";

    /// <summary>The version of <see cref="KnowledgeCitation"/>'s data.</summary>
    public const int KnowledgeCitationVersion = 1;

    /// <summary>A structured declarative UI card; its data is <see cref="Meshstead.UiCards.UiCardPartData"/>.</summary>
    public const string UiCard = "ui-card";

    /// <summary>The version of <see cref="UiCard"/>'s data.</summary>
    public const int UiCardVersion = 1;

    /// <summary>An interactive sandboxed MCP App (SEP-1865); its data is <see cref="Meshstead.Mcp.McpAppPartData"/>.</summary>
    public const string McpApp = "mcp-app";

    /// <summary>The version of <see cref="McpApp"/>'s data.</summary>
    public const int McpAppVersion = 1;
}

/// <summary>Extends an active tool call's turn lease while it is paused on interactive MCP elicitation.</summary>
public sealed record ToolCallLeaseExtended(Guid TurnId, string CallId, DateTimeOffset CallsEndBy, DateTimeOffset At) : ITurnEvent;
