using Marten;
using Meshstead.Addressing;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public enum EditResendOutcome { InPlace, Branched }

public sealed record EditAndResendRequest(string? Text, string? BranchTitle = null);

public sealed record EditAndResendResult(
    EditResendOutcome Outcome,
    Guid ThreadId,
    Guid MessageId,
    string Text,
    DateTimeOffset EditedAt,
    int QueuedTurns,
    IReadOnlyList<Guid>? SupersededMessageIds = null,
    string? BranchTitle = null,
    Guid? BranchedFromThreadId = null,
    Guid? BranchedFromMessageId = null);

public static class EditAndResendEndpoint
{
    public const string BoardCardTitle = "Board card messages cannot be resent.";

    /// <summary>Member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>) declared before <see cref="Validate"/> so non-members always receive 404.</summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>Refuses archived rooms with 409, invalid text or oversized branch title with 400.</summary>
    public static ProblemDetails Validate(EditAndResendRequest? cmd, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        var text = cmd?.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > Messages.MaxLength)
            return Refusals.BadRequest(PostMessageEndpoint.TextTitle);
        if (cmd?.BranchTitle?.Trim() is { Length: > Messages.MaxTitleLength })
            return Refusals.BadRequest(StartThreadEndpoint.TitleLengthTitle);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Edits the caller's message and re-runs addressing/turns.
    /// At the tail of the thread (no non-superseded messages after it except agent replies to it), edits in place and
    /// permanently retires prior tail replies/steps/artifacts (200 OK).
    /// Mid-thread, branches strictly before the message, posts the edited message with cloned attachments and inherited
    /// <c>OffRecord</c>, and runs addressing/turns on the new branch (201 Created).
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/messages/{messageId}/resend")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        Guid threadId,
        Guid messageId,
        EditAndResendRequest cmd,
        [NotBody] ConversationThread preLockThread,
        [NotBody] Room preLockRoom,
        [NotBody] Person caller,
        IDocumentSession session,
        IOrgSnapshotSource snapshots,
        IArtifactFileStore files,
        ArtifactSettings artifactSettings,
        ChatArtifactStore artifactStore,
        EngagementSettings engagement,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        var text = cmd.Text!.Trim();
        var message = await session.LoadAsync<MessageRecord>(messageId, ct);
        if (message is null || message.ThreadId != threadId || message.SupersededAt is not null)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        if (message.AuthorKind != AuthorKind.Person
            || !string.Equals(message.AuthorId, caller.Id.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return (TypedResults.Problem(Refusals.Forbidden()), []);
        }

        if (message.BoardCardId is not null)
            return (TypedResults.Problem(Refusals.Conflict(BoardCardTitle)), []);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var now = clock.GetUtcNow();
        var reader = new MartenConversationReader(session);
        var preLockRoomAudience = preLockRoom.People.Select(p => new PersonId(p)).ToHashSet();

        var preTail = await reader.ReadTailShapeAsync(new ThreadId(threadId), message.Version, ct);
        var preIsTail = preTail.All(m => m.AuthorKind == AuthorKind.Agent && m.InReplyTo == message.Id);

        BranchPlan? plan = null;
        List<MessageAttachment>? clonedEditedAttachments = null;
        var newEditedMessageId = Guid.NewGuid();

        if (!preIsTail)
        {
            var prepared = await PreparePathBBranchAsync(
                session, reader, files, artifactSettings, preLockThread, preLockRoom, caller, org,
                message, newEditedMessageId, cmd.BranchTitle, now, ct);
            if (!ReferenceEquals(prepared.Problem, WolverineContinue.NoProblems) || prepared.Plan is null)
                return (TypedResults.Problem(prepared.Problem), []);
            plan = prepared.Plan;
            clonedEditedAttachments = prepared.ClonedEditedAttachments;
        }

        try
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
            if (stream.Aggregate is not { Closed: false } lockedSource)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.NotFound()), []);
            }

            var currentRoom = await session.LoadAsync<Room>(lockedSource.RoomId, ct);
            if (currentRoom is not { Gone: false } || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.NotFound()), []);
            }
            if (currentRoom.Archived)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);
            }

            var currentMessage = await session.LoadAsync<MessageRecord>(messageId, ct);
            if (currentMessage is null || currentMessage.ThreadId != threadId || currentMessage.SupersededAt is not null)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.NotFound()), []);
            }
            if (currentMessage.AuthorKind != AuthorKind.Person
                || !string.Equals(currentMessage.AuthorId, caller.Id.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.Forbidden()), []);
            }
            if (currentMessage.BoardCardId is not null)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.Conflict(BoardCardTitle)), []);
            }

            var afterShapes = await reader.ReadTailShapeAsync(new ThreadId(threadId), currentMessage.Version, ct);
            var isTail = afterShapes.All(m => m.AuthorKind == AuthorKind.Agent && m.InReplyTo == currentMessage.Id);

            var existingTurns = await session.Query<TurnRecord>()
                .Where(t => t.ThreadId == threadId && t.TriggerMessageId == currentMessage.Id)
                .ToListAsync(ct);
            var preservedEffort = currentMessage.ReasoningEffort
                ?? existingTurns.FirstOrDefault(t => !t.EffortAutoSelected && t.ReasoningEffort is not null)?.ReasoningEffort;

            var names = await AuthorNames.LoadAsync(session, currentRoom.OrgId, ct);
            var accessibleAgents = await ThreadPosting.AccessibleRoomAgentsAsync(session, currentRoom, caller, ct);

            if (isTail)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                plan = null;

                if (await ThreadBrancher.IsInFlightAsync(lockedSource, session, turnSettings, clock, ct))
                    return (TypedResults.Problem(Refusals.Conflict(ThreadBrancher.ActiveTurnRefusal)), []);

                var retireTargets = await reader.ReadAttemptGroupForRetirementAsync(
                    new ThreadId(threadId), currentMessage.Id, onlyAgentAuthorId: null, ct);
                var callerVisibleReplies = await reader.ReadRegeneratedAttemptsAsync(
                    new ThreadId(threadId), [currentMessage.Id], new HashSet<PersonId> { new(caller.Id) }, org, ct);
                var callerVisibleIds = callerVisibleReplies.Select(r => r.Id).ToList();

                var retiredTurnIds = existingTurns.Select(t => t.Id).ToHashSet();
                foreach (var target in retireTargets)
                {
                    if (target.TurnId is { } tid)
                        retiredTurnIds.Add(tid);
                }

                var retiredArtifacts = await artifactStore.ListForTurnsForRetirementAsync(threadId, retiredTurnIds, ct);
                foreach (var artifact in retiredArtifacts)
                    session.Delete(artifact);

                if (retiredTurnIds.Count > 0)
                {
                    var turnIdArray = retiredTurnIds.ToArray();
                    session.DeleteWhere<TurnStepRecord>(s => s.ThreadId == threadId && turnIdArray.Contains(s.TurnId));
                }

                var retireMessageIds = retireTargets.Select(r => r.MessageId).ToArray();
                if (retireMessageIds.Length > 0)
                {
                    session.DeleteWhere<ChatAttachment>(a => a.ThreadId == threadId && a.MessageId != null && retireMessageIds.Contains(a.MessageId.Value));
                    session.DeleteWhere<Meshstead.Delivery.Delivery>(d => d.ThreadId == threadId && d.MessageId != null && retireMessageIds.Contains(d.MessageId.Value));
                }

                var textChanged = !string.Equals(currentMessage.Text, text, StringComparison.Ordinal);
                var editedAt = textChanged ? now : (currentMessage.EditedAt ?? now);
                if (textChanged)
                    stream.AppendOne(new MessageEdited(messageId, threadId, currentRoom.Id, currentRoom.OrgId, text, now));

                foreach (var tid in retiredTurnIds)
                {
                    if (!lockedSource.RetiredTurns.Contains(tid))
                    {
                        stream.AppendOne(new TurnSuperseded(
                            tid, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, now, SupersedeKind.EditResend));
                    }
                }

                foreach (var reply in retireTargets)
                {
                    stream.AppendOne(new MessageSuperseded(
                        reply.MessageId, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, now, SupersedeKind.EditResend));
                }

                var agents = currentRoom.Agents
                    .Where(a => accessibleAgents is null || accessibleAgents.Contains(a))
                    .Select(a => new RoomAgent(a, names.Agent(a)))
                    .ToList();
                var otherPeople = currentRoom.People.Where(p => p != caller.Id).Select(names.Person).ToList();
                var decision = Meshstead.Addressing.Addressing.Decide(
                    text,
                    currentRoom.Kind,
                    agents,
                    otherPeople,
                    lockedSource.Engaged,
                    now,
                    engagement,
                    dismissed: lockedSource.Dismissed);

                foreach (var ending in decision.Ended)
                    stream.AppendOne(new AgentDisengaged(ending.Agent, ending.Reason, null, ending.At));
                foreach (var agent in decision.Engage)
                    stream.AppendOne(new AgentEngaged(agent, caller.Id, messageId, now));

                var outgoing = new OutgoingMessages();
                var queuedTurns = 0;
                foreach (var turn in decision.Turns.DistinctBy(t => t.Agent, StringComparer.Ordinal))
                {
                    var ordinal = 1;
                    TurnId resendTurnId;
                    while (true)
                    {
                        resendTurnId = TurnIds.ForEditResend(messageId, turn.Agent, ordinal);
                        if (await session.LoadAsync<TurnRecord>(resendTurnId.Value, ct) is null) break;
                        ordinal++;
                    }

                    stream.AppendOne(new TurnQueued(resendTurnId.Value, turn.Agent, messageId, turn.Mode));
                    var run = new RunTurn(
                        threadId,
                        messageId,
                        turn.Agent,
                        turn.Mode,
                        turn.NamedPlainly,
                        TurnId: resendTurnId.Value,
                        ReasoningEffort: preservedEffort);
                    if (turn.Mode == TurnMode.Optional && engagement.Debounce > TimeSpan.Zero)
                        outgoing.Add(run.DelayedFor(engagement.Debounce));
                    else
                        outgoing.Add(run);
                    queuedTurns++;
                }

                if (textChanged)
                {
                    outgoing.Add(new BroadcastMessageEdited(messageId, threadId));
                    outgoing.Add(new RedactMessage(threadId, messageId));
                }

                foreach (var reply in retireTargets)
                {
                    outgoing.Add(new BroadcastMessageSuperseded(
                        reply.MessageId, threadId, currentRoom.Id, currentRoom.OrgId, reply.Scope, SupersedeKind.EditResend, null));
                    outgoing.Add(new RedactMessage(threadId, reply.MessageId));
                }

                var blobIdsToDelete = retireTargets
                    .SelectMany(r => r.AttachmentIds ?? [])
                    .Concat(retiredArtifacts.Select(a => a.Id))
                    .Distinct(StringComparer.Ordinal);
                foreach (var blobId in blobIdsToDelete)
                    outgoing.Add(new DeleteAttachmentBlob(threadId, blobId));

                if (decision.Ended.Count > 0 || decision.Engage.Count > 0)
                    outgoing.Add(new EngagementChanged(threadId));

                return (
                    TypedResults.Ok(new EditAndResendResult(
                        EditResendOutcome.InPlace,
                        threadId,
                        messageId,
                        text,
                        editedAt,
                        queuedTurns,
                        SupersededMessageIds: callerVisibleIds)),
                    outgoing);
            }

            // Path B: mid-thread edit -> branch strictly before message and post edited message onto new branch.
            if (plan is null)
            {
                var prepared = await PreparePathBBranchAsync(
                    session, reader, files, artifactSettings, preLockThread, preLockRoom, caller, org,
                    message, newEditedMessageId, cmd.BranchTitle, now, ct);
                if (!ReferenceEquals(prepared.Problem, WolverineContinue.NoProblems) || prepared.Plan is null)
                    return (TypedResults.Problem(prepared.Problem), []);
                plan = prepared.Plan;
                clonedEditedAttachments = prepared.ClonedEditedAttachments;
            }

            var recheck = await ThreadBrancher.ValidateLockedAsync(
                session, preLockThread, lockedSource, currentRoom, preLockRoomAudience, plan, ct);
            if (!ReferenceEquals(recheck, WolverineContinue.NoProblems))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(recheck), []);
            }

            var (_, postCascade, postQueuedTurns) = ThreadPosting.AppendPost(
                plan.InitialEvents,
                thread: null,
                plan.NewThreadId,
                currentRoom,
                caller,
                text,
                names,
                now,
                engagement,
                newEditedMessageId,
                clonedEditedAttachments,
                accessibleAgents,
                preservedEffort,
                offRecord: lockedSource.OffRecord);

            var branchOutgoing = new OutgoingMessages();
            ThreadBrancher.CommitBranch(session, stream, plan, currentRoom, caller.Id, now, branchOutgoing);
            foreach (var msg in postCascade)
                branchOutgoing.Add(msg);

            return (
                TypedResults.Created(
                    $"/api/threads/{plan.NewThreadId}",
                    new EditAndResendResult(
                        EditResendOutcome.Branched,
                        plan.NewThreadId,
                        newEditedMessageId,
                        text,
                        now,
                        postQueuedTurns,
                        BranchTitle: plan.BranchTitle,
                        BranchedFromThreadId: threadId,
                        BranchedFromMessageId: message.Id)),
                branchOutgoing);
        }
        catch
        {
            await ThreadBrancher.AbortPlanAsync(plan, files);
            throw;
        }
    }

    private static async Task<(ProblemDetails Problem, BranchPlan? Plan, List<MessageAttachment>? ClonedEditedAttachments)> PreparePathBBranchAsync(
        IQuerySession session,
        IConversationReader reader,
        IArtifactFileStore files,
        ArtifactSettings artifactSettings,
        ConversationThread source,
        Room room,
        Person caller,
        OrgSnapshot org,
        MessageRecord targetMessage,
        Guid newEditedMessageId,
        string? branchTitle,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var (prepProblem, preparedPlan) = await ThreadBrancher.PrepareBranchBeforeMessageAsync(
            session, reader, files, artifactSettings, source, room, caller, org, targetMessage, branchTitle, now, ct);
        if (!ReferenceEquals(prepProblem, WolverineContinue.NoProblems) || preparedPlan is null)
            return (prepProblem, null, null);

        var cloneState = new AttachmentCloneState(preparedPlan.RemainingThreadBytes);
        List<MessageAttachment>? clonedEdited;
        try
        {
            clonedEdited = await ThreadBrancher.CloneAttachmentsForMessageAsync(
                session,
                files,
                artifactSettings,
                source.Id,
                preparedPlan.NewThreadId,
                room,
                caller.Id,
                newEditedMessageId,
                Scope.Room(new RoomId(room.Id)).ToString(),
                now,
                targetMessage.Attachments,
                cloneState,
                ct);
        }
        catch
        {
            if (preparedPlan.WroteAnyBlobs || cloneState.WroteAnyBlobs)
            {
                try { await files.DeleteThreadAsync(preparedPlan.NewThreadId); } catch { }
            }
            throw;
        }

        if (cloneState.Staged.Count > 0)
            preparedPlan.StagedAttachments.AddRange(cloneState.Staged);

        var updatedPlan = preparedPlan with
        {
            RemainingThreadBytes = cloneState.RemainingBytes,
            WroteAnyBlobs = preparedPlan.WroteAnyBlobs || cloneState.WroteAnyBlobs,
        };
        return (WolverineContinue.NoProblems, updatedPlan, clonedEdited);
    }
}
