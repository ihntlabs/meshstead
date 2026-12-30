using JasperFx.Events;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

internal sealed record MessageSnapshot(
    Guid Id,
    long Version,
    DateTimeOffset? EditedAt,
    string Scope,
    string Text,
    DateTimeOffset? SupersededAt,
    SupersedeKind? SupersededKind);

internal sealed record BranchPlan(
    Guid NewThreadId,
    string BranchTitle,
    Guid SourceMessageId,
    bool OffRecord,
    Dictionary<Guid, Guid> IdMap,
    List<object> InitialEvents,
    List<ChatAttachment> StagedAttachments,
    List<MessageSnapshot> Snapshots,
    long RemainingThreadBytes,
    bool CarriedSummary,
    bool WroteAnyBlobs);

internal sealed class AttachmentCloneState(long remainingBytes)
{
    public long RemainingBytes { get; set; } = remainingBytes;
    public bool WroteAnyBlobs { get; set; }
    public List<ChatAttachment> Staged { get; } = [];
}

/// <summary>
/// Two-phase branch builder (Prepare pre-lock -> Validate &amp; Commit under lock) shared by
/// <see cref="BranchThreadEndpoint"/>, <see cref="RegenerateTurnEndpoint"/> Path B, and
/// <see cref="EditAndResendEndpoint"/> Path B. Never calls <c>SaveChangesAsync</c>.
/// </summary>
internal static class ThreadBrancher
{
    public const int MaxBranchCopiedMessages = 200;
    public const string PrivateBranchRefusal = "This message is private to you and cannot be branched into a shared conversation.";
    public const string PrivateRegenerateRefusal = "This reply answers a private message and cannot be regenerated into a shared branch.";
    public const string ConversationChangedRefusal = "The conversation changed while branching. Try again.";
    public const string ActiveTurnRefusal = "Wait for the current turn to finish or stop it first.";

    public static readonly TimeSpan StaleJobPendingCutoff = TimeSpan.FromMinutes(1);

    public static async Task<bool> IsInFlightAsync(
        ConversationThread thread,
        IQuerySession session,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var activeTurnExpired = false;
        if (thread.ActiveTurn is { } activeId)
        {
            var batch = session.CreateBatchQuery();
            var recordRead = batch.Load<TurnRecord>(activeId);
            var leaseRead = batch.Load<TurnLeaseRecord>(activeId);
            await batch.Execute(ct);
            var activeRecord = await recordRead;
            var activeLease = await leaseRead;
            activeTurnExpired = activeRecord is null
                || (TurnLease.End(activeRecord, turnSettings, activeLease) is { } end && end <= now);
        }

        if ((thread.ActiveTurn is not null && !activeTurnExpired)
            || thread.ParkedTurns.Count > 0
            || thread.PendingApprovals.Count > 0
            || thread.Waiting.Count > 0)
        {
            return true;
        }

        if (thread.PendingTurns.Count == 0 && thread.PendingRequiredTurns.Count == 0)
            return false;

        var livePending = await LivePendingAgentsAsync(thread, session, now, ct);
        return livePending.Count > 0;
    }

    /// <summary>
    /// Returns agents with a live queued entry in <see cref="ConversationThread.PendingTurns"/> or
    /// <see cref="ConversationThread.PendingRequiredTurns"/>, ignoring missing/non-queued records and stale unstarted
    /// <see cref="AuthorKind.Job"/> turns (intentionally left <see cref="TurnStatus.Queued"/> for <c>JobRuns</c>).
    /// Never applies an age cutoff to non-job triggers because in-place edit-and-resend reuses <see cref="MessagePosted.At"/>.
    /// </summary>
    public static async Task<HashSet<string>> LivePendingAgentsAsync(
        ConversationThread thread,
        IQuerySession session,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var live = new HashSet<string>(StringComparer.Ordinal);
        if (thread.PendingTurns.Count == 0 && thread.PendingRequiredTurns.Count == 0)
            return live;

        var pendingEntries = new Dictionary<Guid, string>(thread.PendingTurns);
        foreach (var (turnId, agent) in thread.PendingRequiredTurns)
            pendingEntries.TryAdd(turnId, agent);

        var pendingRecords = (await session.LoadManyAsync<TurnRecord>(ct, pendingEntries.Keys))
            .ToDictionary(t => t.Id);
        var triggerIds = pendingRecords.Values
            .Where(t => t.Status == TurnStatus.Queued)
            .Select(t => t.TriggerMessageId)
            .Distinct()
            .ToArray();
        var triggers = triggerIds.Length > 0
            ? (await session.LoadManyAsync<MessageRecord>(ct, triggerIds)).ToDictionary(m => m.Id)
            : new Dictionary<Guid, MessageRecord>();

        foreach (var (turnId, agent) in pendingEntries)
        {
            if (!pendingRecords.TryGetValue(turnId, out var turn) || turn.Status != TurnStatus.Queued)
                continue;
            if (triggers.TryGetValue(turn.TriggerMessageId, out var trigger)
                && trigger.AuthorKind == AuthorKind.Job
                && trigger.At + StaleJobPendingCutoff <= now)
            {
                continue;
            }
            live.Add(agent);
        }

        return live;
    }

    public static async Task AbortPlanAsync(BranchPlan? plan, IArtifactFileStore files)
    {
        if (plan is not { WroteAnyBlobs: true }) return;
        try
        {
            await files.DeleteThreadAsync(plan.NewThreadId);
        }
        catch
        {
            // Best-effort cleanup; SweepOrphanedDraftAttachmentsHandler self-heals any surviving orphan folder.
        }
    }

    public static Task<(ProblemDetails, BranchPlan?)> PrepareBranchUpToMessageAsync(
        IQuerySession query,
        IConversationReader reader,
        IArtifactFileStore files,
        ArtifactSettings settings,
        ConversationThread source,
        Room room,
        Person caller,
        OrgSnapshot org,
        MessageRecord targetMessage,
        string? requestedTitle,
        string privateRefusalTitle,
        DateTimeOffset now,
        CancellationToken ct) =>
        PrepareBranchAsync(
            query,
            reader,
            files,
            settings,
            source,
            room,
            caller,
            org,
            targetMessage,
            includeTargetMessage: true,
            requestedTitle,
            privateRefusalTitle,
            now,
            ct);

    public static Task<(ProblemDetails, BranchPlan?)> PrepareBranchBeforeMessageAsync(
        IQuerySession query,
        IConversationReader reader,
        IArtifactFileStore files,
        ArtifactSettings settings,
        ConversationThread source,
        Room room,
        Person caller,
        OrgSnapshot org,
        MessageRecord targetMessage,
        string? requestedTitle,
        DateTimeOffset now,
        CancellationToken ct) =>
        PrepareBranchAsync(
            query,
            reader,
            files,
            settings,
            source,
            room,
            caller,
            org,
            targetMessage,
            includeTargetMessage: false,
            requestedTitle,
            PrivateBranchRefusal,
            now,
            ct);

    private static async Task<(ProblemDetails, BranchPlan?)> PrepareBranchAsync(
        IQuerySession query,
        IConversationReader reader,
        IArtifactFileStore files,
        ArtifactSettings settings,
        ConversationThread source,
        Room room,
        Person caller,
        OrgSnapshot org,
        MessageRecord targetMessage,
        bool includeTargetMessage,
        string? requestedTitle,
        string privateRefusalTitle,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var roomAudience = room.People.Select(p => new PersonId(p)).ToHashSet();
        var callerAudience = new HashSet<PersonId> { new(caller.Id) };

        BranchHistorySlice slice;
        List<MessageRecord> copiedMessages;

        if (includeTargetMessage)
        {
            if (!VisibilityPolicy.UsableFor(callerAudience, targetMessage.ToVisibility(), org))
                return (Refusals.NotFound(), null);
            if (!VisibilityPolicy.UsableFor(roomAudience, targetMessage.ToVisibility(), org))
                return (Refusals.Conflict(privateRefusalTitle), null);

            if (targetMessage.SupersededKind == SupersedeKind.Regenerate)
            {
                slice = await reader.ReadBranchSliceAsync(
                    new ThreadId(source.Id),
                    new RoomId(room.Id),
                    targetMessage.Version - 1,
                    roomAudience,
                    org,
                    MaxBranchCopiedMessages - 1,
                    ct);
                copiedMessages = slice.Messages
                    .Where(m => !(m.AuthorKind == AuthorKind.Agent
                        && m.InReplyTo == targetMessage.InReplyTo
                        && string.Equals(m.AuthorId, targetMessage.AuthorId, StringComparison.Ordinal)))
                    .ToList();
                copiedMessages.Add(targetMessage);
            }
            else
            {
                slice = await reader.ReadBranchSliceAsync(
                    new ThreadId(source.Id),
                    new RoomId(room.Id),
                    targetMessage.Version,
                    roomAudience,
                    org,
                    MaxBranchCopiedMessages,
                    ct);
                copiedMessages = [.. slice.Messages];
            }
        }
        else
        {
            slice = await reader.ReadBranchSliceAsync(
                new ThreadId(source.Id),
                new RoomId(room.Id),
                targetMessage.Version - 1,
                roomAudience,
                org,
                MaxBranchCopiedMessages,
                ct);
            copiedMessages = [.. slice.Messages];
        }

        var newThreadId = Guid.NewGuid();
        var idMap = copiedMessages.ToDictionary(m => m.Id, _ => Guid.NewGuid());
        var branchTitle = !string.IsNullOrWhiteSpace(requestedTitle)
            ? requestedTitle.Trim()
            : ThreadBranchNaming.DefaultTitleFor(source.Title, Messages.MaxTitleLength);

        var initialEvents = new List<object>(copiedMessages.Count + 3)
        {
            new ThreadStarted(
                newThreadId,
                room.Id,
                room.OrgId,
                branchTitle,
                caller.Id,
                BranchedFromThreadId: source.Id,
                BranchedFromTitle: source.Title,
                BranchedFromMessageId: targetMessage.Id),
        };

        if (source.OffRecord)
            initialEvents.Add(new RecordingChanged(true, caller.Id, now));

        var priorSummary = slice.PriorSummary;
        if (!source.OffRecord
            && source.FirstOffRecordAt is { } offAt
            && priorSummary is { } s
            && s.At >= offAt)
        {
            priorSummary = null;
        }

        var carriedSummary = priorSummary is not null;
        if (priorSummary is not null)
        {
            var audienceGuids = room.People.Distinct().OrderBy(g => g).ToList();
            Dictionary<string, ActiveChecklist>? carriedChecklists = null;
            if (source.ActiveChecklists.Count > 0)
            {
                foreach (var (agent, checklist) in source.ActiveChecklists)
                {
                    if (checklist.Tasks is { Count: > 0 }
                        && checklist.Audience is { Count: > 0 }
                        && room.People.All(p => checklist.Audience.Contains(p)))
                    {
                        carriedChecklists ??= new Dictionary<string, ActiveChecklist>(StringComparer.Ordinal);
                        carriedChecklists[agent] = new ActiveChecklist([.. audienceGuids], [.. checklist.Tasks]);
                    }
                }
            }

            initialEvents.Add(new ThreadContinuedFrom(
                Guid.NewGuid(),
                newThreadId,
                room.Id,
                room.OrgId,
                source.Id,
                source.Title,
                audienceGuids,
                priorSummary.Text,
                now,
                ActiveChecklist: null,
                OffRecord: source.OffRecord,
                ActiveChecklists: carriedChecklists));
        }

        var cloneState = new AttachmentCloneState(settings.MaxThreadBytes);
        var snapshots = new List<MessageSnapshot>(copiedMessages.Count);

        try
        {
            foreach (var m in copiedMessages)
            {
                var newMessageId = idMap[m.Id];
                var clonedAttachments = await CloneAttachmentsForMessageAsync(
                    query,
                    files,
                    settings,
                    source.Id,
                    newThreadId,
                    room,
                    caller.Id,
                    newMessageId,
                    m.Scope,
                    m.At,
                    m.Attachments,
                    cloneState,
                    ct);

                var mappedReplyTo = m.InReplyTo is { } oldReply && idMap.TryGetValue(oldReply, out var mapped)
                    ? mapped
                    : (Guid?)null;

                initialEvents.Add(new MessagePosted(
                    newMessageId,
                    newThreadId,
                    room.Id,
                    room.OrgId,
                    m.AuthorKind,
                    m.AuthorId,
                    m.Text,
                    m.Scope,
                    m.At,
                    TurnId: null,
                    InReplyTo: mappedReplyTo,
                    Job: m.Job,
                    OffRecord: m.OffRecord,
                    Fallback: m.Fallback,
                    Process: m.Process,
                    Subagent: m.Subagent,
                    Attachments: clonedAttachments,
                    BoardCardId: null,
                    ActsFor: m.ActsFor,
                    AgentHop: m.AgentHop,
                    RoutingNote: m.RoutingNote,
                    ReasoningEffort: m.ReasoningEffort));

                snapshots.Add(new MessageSnapshot(m.Id, m.Version, m.EditedAt, m.Scope, m.Text, m.SupersededAt, m.SupersededKind));
            }
        }
        catch
        {
            if (cloneState.WroteAnyBlobs)
            {
                try { await files.DeleteThreadAsync(newThreadId); } catch { }
            }
            throw;
        }

        return (
            WolverineContinue.NoProblems,
            new BranchPlan(
                newThreadId,
                branchTitle,
                targetMessage.Id,
                source.OffRecord,
                idMap,
                initialEvents,
                cloneState.Staged,
                snapshots,
                cloneState.RemainingBytes,
                carriedSummary,
                cloneState.WroteAnyBlobs));
    }

    public static async Task<List<MessageAttachment>?> CloneAttachmentsForMessageAsync(
        IQuerySession query,
        IArtifactFileStore files,
        ArtifactSettings settings,
        Guid sourceThreadId,
        Guid newThreadId,
        Room room,
        Guid fallbackUploader,
        Guid newMessageId,
        string messageScope,
        DateTimeOffset createdAt,
        IReadOnlyList<MessageAttachment>? attachments,
        AttachmentCloneState cloneState,
        CancellationToken ct)
    {
        if (attachments is not { Count: > 0 } || cloneState.RemainingBytes <= 0)
            return null;

        var loaded = (await query.LoadManyAsync<ChatAttachment>(ct, attachments.Select(a => a.AttachmentId)))
            .ToDictionary(a => a.Id, StringComparer.Ordinal);

        var clonedList = new List<MessageAttachment>();
        foreach (var att in attachments.Take(settings.MaxAttachmentsPerMessage))
        {
            var maxForFile = Math.Min(settings.MaxFileBytes, cloneState.RemainingBytes);
            if (maxForFile <= 0) break;

            await using var readStream = await files.OpenReadAsync(sourceThreadId, att.AttachmentId, ct);
            if (readStream is null) continue;

            var newAttachmentId = ArtifactIds.New();
            var stored = await files.WriteAsync(newThreadId, newAttachmentId, readStream, maxForFile, ct);
            if (stored is null) continue;

            cloneState.WroteAnyBlobs = true;
            cloneState.RemainingBytes -= stored.Size;

            loaded.TryGetValue(att.AttachmentId, out var loadedAtt);
            var clonedDoc = new ChatAttachment
            {
                Id = newAttachmentId,
                ThreadId = newThreadId,
                RoomId = room.Id,
                OrgId = room.OrgId,
                UploadedBy = loadedAtt?.UploadedBy ?? fallbackUploader,
                MessageId = newMessageId,
                FileName = att.FileName,
                FileExtension = att.FileExtension,
                MediaType = att.MediaType,
                Kind = att.Kind,
                Size = stored.Size,
                Sha256 = stored.Sha256,
                Scope = loadedAtt is { Scope.Length: > 0 } ? loadedAtt.Scope : messageScope,
                CreatedAt = loadedAtt?.CreatedAt ?? createdAt,
            };

            cloneState.Staged.Add(clonedDoc);
            clonedList.Add(clonedDoc.ToMessageAttachment());
        }

        return clonedList.Count > 0 ? clonedList : null;
    }

    public static async Task<ProblemDetails> ValidateLockedAsync(
        IDocumentSession session,
        ConversationThread preLockSource,
        ConversationThread lockedSource,
        Room currentRoom,
        IReadOnlySet<PersonId> preLockRoomAudience,
        BranchPlan plan,
        CancellationToken ct)
    {
        if (lockedSource.OffRecord != preLockSource.OffRecord
            || lockedSource.FirstOffRecordAt != preLockSource.FirstOffRecordAt
            || !currentRoom.People.All(p => preLockRoomAudience.Contains(new PersonId(p))))
        {
            return Refusals.Conflict(ConversationChangedRefusal);
        }

        if (plan.Snapshots.Count > 0)
        {
            var currentMessages = (await session.LoadManyAsync<MessageRecord>(ct, plan.Snapshots.Select(s => s.Id)))
                .ToDictionary(m => m.Id);

            foreach (var snap in plan.Snapshots)
            {
                if (!currentMessages.TryGetValue(snap.Id, out var current)
                    || current.SupersededKind == SupersedeKind.EditResend
                    || current.SupersededAt != snap.SupersededAt
                    || current.SupersededKind != snap.SupersededKind
                    || current.EditedAt != snap.EditedAt
                    || !string.Equals(current.Scope, snap.Scope, StringComparison.Ordinal)
                    || !string.Equals(current.Text, snap.Text, StringComparison.Ordinal))
                {
                    return Refusals.Conflict(ConversationChangedRefusal);
                }
            }
        }

        return WolverineContinue.NoProblems;
    }

    public static void CommitBranch(
        IDocumentSession session,
        IEventStream<ConversationThread> sourceStream,
        BranchPlan plan,
        Room currentRoom,
        Guid callerId,
        DateTimeOffset now,
        OutgoingMessages outgoing)
    {
        foreach (var att in plan.StagedAttachments)
            session.Insert(att);
        session.Events.StartStream<ConversationThread>(plan.NewThreadId, plan.InitialEvents.ToArray());
        sourceStream.AppendOne(new ThreadBranched(plan.NewThreadId, plan.BranchTitle, plan.SourceMessageId, callerId, now));
        outgoing.Add(LifecycleNotice.ThreadChanged(currentRoom, sourceStream.Aggregate!.Id));
        outgoing.Add(LifecycleNotice.ThreadChanged(currentRoom, plan.NewThreadId));
    }
}
