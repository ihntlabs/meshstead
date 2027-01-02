using Meshstead.Agents;

namespace Meshstead.Rooms;

/// <summary>Who wrote a message. Stored as a number: new members go at the end. <see cref="Job"/>: a job's message (<see cref="JobPost"/>). <see cref="Process"/>: a background process completion notice (<see cref="ProcessPost"/>). <see cref="Subagent"/>: a delegated subagent completion notice (<see cref="SubagentPost"/>).</summary>
public enum AuthorKind { Person, Agent, Job, Process, Subagent }

/// <summary>A chat began.</summary>
public sealed record ThreadStarted(
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    string Title,
    Guid StartedBy,
    Guid? ContinuedFromThreadId = null,
    string? ContinuedFromTitle = null,
    Guid? BranchedFromThreadId = null,
    string? BranchedFromTitle = null,
    Guid? BranchedFromMessageId = null);

/// <summary>A linked child branch thread was created from <see cref="SourceMessageId"/> in this thread.</summary>
public sealed record ThreadBranched(
    Guid BranchThreadId,
    string BranchTitle,
    Guid SourceMessageId,
    Guid By,
    DateTimeOffset At);

/// <summary>This thread was continued in a linked fresh thread so future turns run on a new short stream.</summary>
public sealed record ThreadContinued(Guid ContinuedToThreadId, string ContinuedToTitle, Guid By, DateTimeOffset At);

/// <summary>
/// Audience-scoped handoff summary carried from a linked parent thread into a fresh continuation stream.
/// Projected into <see cref="ThreadSummaryRecord"/> at <see cref="ThreadSummaryRecord.UpToVersion"/> = 0 so every
/// message posted in the new thread stays visible while the prior context leads the first prompt.
/// </summary>
public sealed record ThreadContinuedFrom(
    Guid SummaryId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    Guid SourceThreadId,
    string SourceTitle,
    List<Guid> Audience,
    string SummaryText,
    DateTimeOffset At,
    List<ChecklistItem>? ActiveChecklist = null,
    bool OffRecord = false,
    Dictionary<string, ActiveChecklist>? ActiveChecklists = null);

/// <summary>Someone in the chat renamed it (<see cref="ConversationThread.Title"/>).</summary>
public sealed record ThreadRenamed(string Title, Guid By, DateTimeOffset At);

/// <summary>
/// The chat was deleted (stored name <c>thread_closed</c>). Nothing writes to a closed thread: a post, a queued turn, a late
/// tool result and a queued tool call all find it closed and stop (see <see cref="ThreadCloser"/>). <see cref="By"/> is
/// the person who deleted it, or whoever the delete was done for.
/// </summary>
public sealed record ThreadClosed(Guid By, DateTimeOffset At);

/// <summary>Every event targeting a specific message carries its message id; <see cref="MessageRecord"/> is keyed on it.</summary>
public interface IMessageEvent
{
    Guid MessageId { get; }
}

/// <summary>
/// A message in a thread. <see cref="AuthorId"/> is a PersonId (as a guid string), an AgentId slug or, for a job's message, the
/// job's id (as a guid string), always taken from the authenticated author, never from the text. An agent's reply carries
/// <see cref="InReplyTo"/>: the message its turn answered. A job's message carries <see cref="Job"/>: which of its messages it
/// is and whom the job acts for; null on every other message, and on every message written before jobs. <see cref="Fallback"/>: on an agent's
/// reply that one of its backups answered, the line that says so (<c>FallbackLine</c>); null on every other message, and on every message
/// written before it existed.
/// </summary>
public sealed record MessagePosted(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    AuthorKind AuthorKind,
    string AuthorId,
    string Text,
    string Scope,
    DateTimeOffset At,
    Guid? TurnId,
    Guid? InReplyTo = null,
    JobPost? Job = null,
    bool OffRecord = false,
    string? Fallback = null,
    ProcessPost? Process = null,
    SubagentPost? Subagent = null,
    List<MessageAttachment>? Attachments = null,
    Guid? BoardCardId = null,
    Guid? ActsFor = null,
    int AgentHop = 0,
    string? RoutingNote = null,
    ReasoningEffort? ReasoningEffort = null) : IMessageEvent;

/// <summary>The person who wrote a message edited its text.</summary>
public sealed record MessageEdited(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    string Text,
    DateTimeOffset EditedAt) : IMessageEvent;

/// <summary>A message was deleted by its author or an org admin.</summary>
public sealed record MessageDeleted(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    Guid DeletedBy,
    DateTimeOffset DeletedAt) : IMessageEvent;

/// <summary>Updates a thread's cached head message pointer after retention pruning deletes the previous head message.</summary>
public sealed record ThreadRetentionHeadReset(Guid? LastMessageId, DateTimeOffset? LastMessageAt);

/// <summary>
/// Why an agent message or turn was superseded:
/// <see cref="Regenerate"/> keeps the prior attempt inspectable in the UI's attempt switcher (&lt; 1 / 2 &gt;) while excluding it from LLM prompts and exports;
/// <see cref="EditResend"/> permanently retires and D2-redacts replies, steps, and artifacts of turns answering a retired/deleted prompt or deleted agent reply group.
/// </summary>
public enum SupersedeKind { Regenerate, EditResend }

/// <summary>Marks an agent reply superseded by an in-place regeneration or edit-and-resend.</summary>
public sealed record MessageSuperseded(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    Guid By,
    DateTimeOffset SupersededAt,
    SupersedeKind Kind = SupersedeKind.Regenerate) : IMessageEvent;

/// <summary>A person or agent added an emoji reaction to a message.</summary>
public sealed record MessageReactionAdded(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    string Emoji,
    AuthorKind ReactorKind,
    string ReactorId,
    DateTimeOffset At) : IMessageEvent;

/// <summary>A person or agent removed an emoji reaction from a message.</summary>
public sealed record MessageReactionRemoved(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    string Emoji,
    AuthorKind ReactorKind,
    string ReactorId,
    DateTimeOffset At) : IMessageEvent;

/// <summary>Someone in the chat changed whether messages posted here are off the record (<see cref="ConversationThread.OffRecord"/>).</summary>
public sealed record RecordingChanged(bool OffRecord, Guid By, DateTimeOffset At);

/// <summary>A person turned yolo mode on for their own turns in this thread until <see cref="Until"/>.</summary>
public sealed record YoloTurnedOn(Guid Person, DateTimeOffset Until, DateTimeOffset At);

/// <summary>A person turned yolo mode off for their own turns in this thread.</summary>
public sealed record YoloTurnedOff(Guid Person, DateTimeOffset At);

public enum TurnMode { Required, Optional }

/// <summary>Every event in a turn's life carries its turn id; <see cref="TurnRecord"/> is keyed on it.</summary>
public interface ITurnEvent
{
    Guid TurnId { get; }
}

/// <summary>
/// A turn claimed its thread. <see cref="At"/> is when, from the turn runner's clock; it is null only on
/// events written before turns had a lease, and such a turn counts as expired. <see cref="NamedPlainly"/>:
/// the agent was named without <c>@</c>, so it may be talked about. <see cref="Audience"/>: the room's people when the
/// turn started; the turn speaks to them, less anyone who has left since, for its whole life
/// (TurnContextBuilder, in the agent module). Null on a start written before audiences were pinned. <see cref="Speaker"/> is the
/// person the turn acts for: its trigger's author, or the owner of the job whose trigger it answers. <see cref="InitiatedBy"/>: who
/// set the turn going, kept for its whole life and read back from its record; null on a start written before it was stored,
/// which was a person's message.
/// </summary>
public sealed record TurnStarted(Guid TurnId, Guid Speaker, string Agent, Guid TriggerMessageId, TurnMode Mode = TurnMode.Required, DateTimeOffset? At = null, bool NamedPlainly = false,
    List<Guid>? Audience = null, List<Initiator>? InitiatedBy = null, int AgentHop = 0, ReasoningEffort? ReasoningEffort = null,
    bool Escalated = false, string? SwitchFromProvider = null, string? SwitchFromModel = null) : ITurnEvent;

/// <summary>
/// A turn found its thread held by another turn and waits for it, in arrival order. It carries everything
/// needed to send its start again, so the turn that frees the thread can hand it on. Not the same as
/// <see cref="TurnQueued"/>, which every turn gets when its message is posted. <see cref="Resume"/>: the turn
/// is a parked one waiting to carry on after its approvals, so it is handed a resume, not a start. An event
/// written before resumes waited in line has no such field, and reads as a start.
/// </summary>
public sealed record TurnWaiting(Guid TurnId, Guid TriggerMessageId, string Agent, TurnMode Mode, bool NamedPlainly, DateTimeOffset At,
    bool Resume = false, bool WaitForAgentIdle = false, ReasoningEffort? ReasoningEffort = null, bool ForceEscalate = false) : ITurnEvent;

public sealed record TurnCompleted(Guid TurnId) : ITurnEvent;
public sealed record TurnFailed(Guid TurnId, string Reason) : ITurnEvent;

public enum DisengageReason { Dismissed, Idle, Drift }

/// <summary>An agent starts listening in a thread: it was named there.</summary>
public sealed record AgentEngaged(string Agent, Guid By, Guid TriggerMessageId, DateTimeOffset At);

/// <summary>An agent stops listening. <see cref="By"/> is the person who sent it away, if anyone.</summary>
public sealed record AgentDisengaged(string Agent, DisengageReason Reason, Guid? By, DateTimeOffset At);

/// <summary>
/// A person in the chat pressed Stop on a running turn (<see cref="ConversationThread.StopReason"/>): it makes no further model call,
/// a card it waits on is withdrawn, and it passes with <see cref="StopReasons.Stopped"/>.
/// </summary>
public sealed record TurnStopRequested(Guid TurnId, Guid By, DateTimeOffset At);

/// <summary>Why a turn was stopped: what its pass (<see cref="TurnPassed.Reason"/>) and a withdrawn card's decline say.</summary>
public static class StopReasons
{
    /// <summary>A person sent a listening agent away.</summary>
    public const string SentAway = "sent-away";

    /// <summary>A person pressed Stop.</summary>
    public const string Stopped = "stopped";
}

/// <summary>A turn was decided on when a message was posted. The newest per agent wins the debounce.</summary>
public sealed record TurnQueued(Guid TurnId, string Agent, Guid TriggerMessageId, TurnMode Mode) : ITurnEvent;

/// <summary>
/// An optional turn that posted nothing: the agent chose silence, or (<see cref="Reason"/>
/// "sent-away") a person sent it away while it was thinking or between its steps.
/// </summary>
public sealed record TurnPassed(Guid TurnId, string? Reason = null) : ITurnEvent;

/// <summary>A queued turn that never ran. Reasons: "superseded", "not-engaged".</summary>
public sealed record TurnSkipped(Guid TurnId, string Agent, Guid TriggerMessageId, string Reason) : ITurnEvent;

/// <summary>Mid-turn steering note sent by a person while a turn is running or awaiting approval.</summary>
public sealed record TurnSteered(Guid TurnId, Guid By, string Text, DateTimeOffset At) : ITurnEvent;

/// <summary>The turn's structured checklist was updated (or cleared when <see cref="Tasks"/> is empty).</summary>
public sealed record TurnChecklistUpdated(Guid TurnId, string Agent, List<ChecklistItem> Tasks, DateTimeOffset At, List<Guid>? Audience = null) : ITurnEvent;

/// <summary>
/// Marks a finished (completed, failed, or stopped) turn superseded so its <see cref="TurnStepRecord"/> tool calls and outputs
/// are excluded from future LLM prompts, compactions, and exports. When <see cref="Kind"/> is <see cref="SupersedeKind.EditResend"/>,
/// the turn's <see cref="Artifacts.ChatArtifact"/>s and <see cref="TurnPartAdded"/> parts are also permanently retired from live reads.
/// </summary>
public sealed record TurnSuperseded(
    Guid TurnId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    Guid By,
    DateTimeOffset SupersededAt,
    SupersedeKind Kind = SupersedeKind.Regenerate) : ITurnEvent;
