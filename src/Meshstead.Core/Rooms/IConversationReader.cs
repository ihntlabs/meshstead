using Meshstead.Orgs;

namespace Meshstead.Rooms;

/// <summary>
/// The single read path for conversation history. Every caller — HTTP or a turn — reads through
/// this, and it returns only records usable by the whole <paramref name="audience"/>.
/// </summary>
public interface IConversationReader
{
    Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, int last, CancellationToken ct,
        long? beforeVersion = null);

    /// <summary>
    /// What a turn may put in its prompt. First the newest summary the whole audience may use: every person in the
    /// audience is in the summary's audience, and every person may see a room-scoped record carrying the summary's
    /// source tags. Then the
    /// messages after that summary (after the thread's start when there is none), at most
    /// <see cref="MartenConversationReader.MaxLast"/> of the newest, exactly as <see cref="ReadAsync"/> returns
    /// them, and the tool steps after the summary that reply to one of them. A summary or a step comes back only
    /// when the whole audience may see the thread's room. Each call's result comes back only when the whole
    /// audience may see that result; otherwise its content is cleared and it is marked withheld. A step's text and its
    /// calls' arguments go with it (<see cref="StepWithholding"/>), except in <paramref name="liveTurn"/>'s own steps, the
    /// turn being decided: what it said and asked came from what this audience may see, and it needs them not to repeat itself.
    /// </summary>
    Task<ConversationContext> ReadContextAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken ct,
        TurnId? liveTurn = null);

    /// <summary>
    /// The messages with these ids that the whole <paramref name="audience"/> may read in their chat now: of this org, of a chat that is
    /// not deleted (a closed chat is gone to everyone, its messages with it), of a room the whole audience is in now (the gate every
    /// history read sits behind), and usable by them as <see cref="ReadAsync"/> decides each one (<see cref="VisibilityPolicy.UsableFor"/>).
    /// In no order; an id of nothing, or of a message the audience may not read, is left out.
    /// </summary>
    Task<IReadOnlyList<MessageRecord>> ReadByIdsAsync(IReadOnlyCollection<Guid> messageIds, IReadOnlySet<PersonId> audience, OrgSnapshot org,
        CancellationToken ct);

    /// <summary>
    /// Returns the subset of <paramref name="messageIds"/> in <paramref name="org"/> that still exist in non-closed chats,
    /// without per-room or per-message audience filtering (used for <see cref="Meshstead.Agents.AgentMemoryScope.Shared"/>).
    /// </summary>
    Task<IReadOnlySet<Guid>> ExistingMessageIdsAsync(IReadOnlyCollection<Guid> messageIds, OrgId org, CancellationToken ct);

    /// <summary>
    /// Reads visible messages after <paramref name="afterVersion"/> (and at most <paramref name="upToVersion"/> when set)
    /// oldest-first, ignoring summaries, up to <paramref name="max"/>.
    /// </summary>
    Task<IReadOnlyList<MessageRecord>> ReadSinceAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org,
        long afterVersion, int max, CancellationToken ct, long? upToVersion = null);

    /// <summary>
    /// Searches past non-off-record messages across open chats in live rooms visible to the entire <paramref name="audience"/>,
    /// returning newest matching messages first with optional before/after context neighbors.
    /// </summary>
    Task<IReadOnlyList<ConversationSearchHit>> SearchAsync(ConversationSearchOptions options, IReadOnlySet<PersonId> audience,
        OrgSnapshot org, CancellationToken ct);

    /// <summary>Maximum rows returned by <see cref="ReadRegeneratedAttemptsAsync"/>.</summary>
    public const int MaxAttemptsQueryRows = 200;

    /// <summary>
    /// Loads visible sibling attempts (active and <see cref="SupersedeKind.Regenerate"/>-superseded, excluding
    /// <see cref="SupersedeKind.EditResend"/>) replying to any trigger in <paramref name="triggerMessageIds"/>, oldest first.
    /// </summary>
    Task<IReadOnlyList<MessageRecord>> ReadRegeneratedAttemptsAsync(
        ThreadId thread,
        IReadOnlyCollection<Guid> triggerMessageIds,
        IReadOnlySet<PersonId> audience,
        OrgSnapshot org,
        CancellationToken ct);

    /// <summary>
    /// Minimal metadata-only shape of non-superseded messages after <paramref name="afterVersion"/> for under-lock
    /// tail vs mid-thread detection. Never returns message text or scope.
    /// </summary>
    Task<IReadOnlyList<TailMessageShape>> ReadTailShapeAsync(
        ThreadId thread,
        long afterVersion,
        CancellationToken ct);

    /// <summary>
    /// Metadata-only lookup of all agent attempts replying to <paramref name="triggerMessageId"/> that are not yet
    /// <see cref="SupersedeKind.EditResend"/>-retired, optionally restricted to <paramref name="onlyAgentAuthorId"/>.
    /// Never returns message text.
    /// </summary>
    Task<IReadOnlyList<AttemptRetirementTarget>> ReadAttemptGroupForRetirementAsync(
        ThreadId thread,
        Guid triggerMessageId,
        string? onlyAgentAuthorId,
        CancellationToken ct);

    /// <summary>
    /// Wall-1-enforced history slice up to and including <paramref name="upToVersionInclusive"/> together with the
    /// newest prior summary usable by the entire <paramref name="audience"/> before the oldest included message.
    /// </summary>
    Task<BranchHistorySlice> ReadBranchSliceAsync(
        ThreadId thread,
        RoomId room,
        long upToVersionInclusive,
        IReadOnlySet<PersonId> audience,
        OrgSnapshot org,
        int maxMessages,
        CancellationToken ct);
}

/// <summary>Minimal metadata for under-lock tail vs mid-thread checks (never carries message text or scope).</summary>
public sealed record TailMessageShape(Guid Id, long Version, AuthorKind AuthorKind, string AuthorId, Guid? InReplyTo);

/// <summary>Metadata-only target for retiring or deleting agent reply attempts under lock (never carries message text).</summary>
public sealed record AttemptRetirementTarget(
    Guid MessageId,
    Guid? TurnId,
    string AuthorId,
    string Scope,
    bool AlreadySuperseded,
    IReadOnlyList<string>? AttachmentIds);

/// <summary>Visible branch history slice together with any prior audience-usable compaction summary.</summary>
public sealed record BranchHistorySlice(
    IReadOnlyList<MessageRecord> Messages,
    ThreadSummaryRecord? PriorSummary);

/// <summary>Parameters constraining a cross-thread conversation search.</summary>
public sealed record ConversationSearchOptions(
    IReadOnlyList<string> Terms,
    Guid? OnlyRoomId = null,
    Guid? OnlyThreadId = null,
    Guid? ExcludeThreadId = null,
    AuthorKind? AuthorKind = null,
    DateTimeOffset? After = null,
    DateTimeOffset? Before = null,
    int Limit = 8,
    int ContextMessages = 1);

/// <summary>One matched message together with its room metadata, thread title, and visible surrounding context.</summary>
public sealed record ConversationSearchHit(
    MessageRecord Message,
    string RoomName,
    RoomKind RoomKind,
    string ThreadTitle,
    IReadOnlyList<MessageRecord> Before,
    IReadOnlyList<MessageRecord> After);

/// <summary>
/// Messages oldest first, and the steps that reply to them in the order they were decided, all after
/// <see cref="Summary"/> when there is one. Every call result a step carries is either readable by the whole
/// audience or withheld (no content, <see cref="StepCall.Withheld"/>). <see cref="Summary"/> is the summary of
/// everything before them that this audience may use, or null.
/// </summary>
public sealed record ConversationContext(IReadOnlyList<MessageRecord> Messages, IReadOnlyList<TurnStepRecord> Steps, ThreadSummaryRecord? Summary = null);

/// <summary>
/// Bounded Mode B retention pruning plan for one open thread, computed under its exclusive stream lock by
/// <see cref="MartenConversationReader.PlanRetentionPruneAsync"/>.
/// </summary>
public sealed record RetentionPrunePlan(
    IReadOnlyList<MessageRecord> PrunableMessages,
    IReadOnlyList<Guid> ExpiredTurnIds,
    IReadOnlyList<Guid> InvalidatedSummaryIds,
    IReadOnlyList<string> StepBlobIds,
    IReadOnlyList<string> McpBundleBlobIds)
{
    public static RetentionPrunePlan Empty { get; } = new([], [], [], [], []);

    public bool IsEmpty => PrunableMessages.Count == 0 && InvalidatedSummaryIds.Count == 0;
}
