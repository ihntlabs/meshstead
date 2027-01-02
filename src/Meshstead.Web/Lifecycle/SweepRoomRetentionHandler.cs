using JasperFx;
using Marten;
using Marten.Exceptions;
using Meshstead.Artifacts;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Config;
using Meshstead.Egress;
using Meshstead.MailCalendar;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Meshstead.Tools.Mcp;
using Meshstead.Vault;
using Meshstead.Web.Chat;
using Npgsql;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// Daily fan-out sweep (<c>03:52 UTC</c>) that pages through rooms with active chat retention policies
/// (<see cref="Room.ChatRetentionDays"/> &gt; 0 and not being deleted) and enqueues one
/// <see cref="SweepRoomChatRetention"/> per room on the dedicated <see cref="SweepRoomRetention.Queue"/> inbox.
/// </summary>
public static class SweepRoomRetentionHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<StreamLockedException>()
            .Or<ConcurrencyException>()
            .Or<NpgsqlException>()
            .RetryWithCooldown(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(250),
                TimeSpan.FromMilliseconds(500),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5));

    public static async Task<OutgoingMessages> Handle(
        SweepRoomRetention m,
        IDocumentSession session,
        CancellationToken ct)
    {
        var query = session.Query<Room>()
            .Where(r => r.ChatRetentionDays > 0 && r.DeletingAt == null);
        if (m.AfterRoomId is { } after)
            query = query.Where(r => r.Id > after);

        var roomIds = await query
            .OrderBy(r => r.Id)
            .Select(r => r.Id)
            .Take(SweepRoomRetention.RoomBatchSize)
            .ToListAsync(ct);

        var outgoing = new OutgoingMessages();
        foreach (var roomId in roomIds)
            outgoing.Add(new SweepRoomChatRetention(roomId, m.Occurrence));

        if (roomIds.Count == SweepRoomRetention.RoomBatchSize)
            outgoing.Add(new SweepRoomRetention(m.Occurrence, roomIds[^1]));

        return outgoing;
    }
}

/// <summary>
/// Bounded per-room chat retention sweep:
/// <list type="bullet">
///   <item>Mode A: closes and retires up to <see cref="SweepRoomChatRetention.MaxThreadsPerPass"/> inactive non-main threads through the existing <see cref="DeleteThread"/> pipeline (never clearing <c>/workspace</c> files).</item>
///   <item>Mode B: prunes up to <see cref="SweepRoomChatRetention.MaxMessagesPerPass"/> expired messages (or expired continuation/compaction summaries) from one open stream per delivery, masking event payloads via <see cref="RedactThreadRetentionBatch"/>.</item>
/// </list>
/// Self-requeues only when progress was made and eligible work may remain.
/// </summary>
public static class SweepRoomChatRetentionHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<StreamLockedException>()
            .Or<ConcurrencyException>()
            .Or<NpgsqlException>()
            .RetryWithCooldown(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(250),
                TimeSpan.FromMilliseconds(500),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5));

    public static async Task<OutgoingMessages> Handle(
        SweepRoomChatRetention m,
        IDocumentSession session,
        EgressApprovalRequestStore egressApprovals,
        VaultRequestStore vaultRequests,
        AdminConfigRequestStore adminConfigRequests,
        MailCalConfigRequestStore mailCalConfigRequests,
        IMcpElicitationCoordinator elicitationCoordinator,
        IOrgSnapshotSource snapshots,
        TimeProvider clock,
        CancellationToken ct)
    {
        var room = await session.LoadAsync<Room>(m.RoomId, ct);
        if (room is null || room.DeletingAt is not null || room.ChatRetentionDays <= 0)
            return [];

        var cutoff = m.Occurrence - TimeSpan.FromDays(room.ChatRetentionDays);
        var now = clock.GetUtcNow();
        var outgoing = new OutgoingMessages();

        var openThreads = await session.Query<ConversationThread>()
            .Where(t => t.RoomId == room.Id && t.ClosedAt == null)
            .OrderBy(t => t.Id)
            .ToListAsync(ct);

        if (openThreads.Count == 0)
            return outgoing;

        // Mode A: retire stale non-main threads in deterministic Guid order.
        var closedThreadIds = new HashSet<Guid>();
        var closedCount = 0;

        foreach (var candidate in openThreads)
        {
            if (IsMainThread(room, candidate.Id))
                continue;
            if ((candidate.LastMessageAt ?? candidate.StartedAt) > cutoff)
                continue;
            if (HasOpenTurnState(candidate))
                continue;
            if (await ThreadActivityReader.HasActiveWorkAsync(session, candidate.Id, ct))
                continue;
            if ((await egressApprovals.ListForThreadAsync(session, room.OrgId, candidate.Id, ct))
                .Any(r => r.Status == EgressApprovalStatus.Pending))
                continue;
            if (await vaultRequests.CountPendingForThreadAsync(candidate.Id, ct) > 0)
                continue;
            if (await adminConfigRequests.CountPendingForThreadAsync(candidate.Id, ct) > 0)
                continue;
            if (await mailCalConfigRequests.CountPendingForThreadAsync(candidate.Id, ct) > 0)
                continue;
            if (await HasActiveWorkCardAsync(session, room.OrgId, candidate.Id, ct))
                continue;

            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(candidate.Id, ct);
            if (stream.Aggregate is not { Closed: false } locked)
                continue;
            if ((locked.LastMessageAt ?? locked.StartedAt) > cutoff)
                continue;
            if (HasOpenTurnState(locked))
                continue;
            if (await HasActiveWorkCardAsync(session, room.OrgId, candidate.Id, ct))
                continue;
            if (await session.LoadAsync<ThreadDeletion>(candidate.Id, ct) is not null)
                continue;

            elicitationCoordinator.CancelForThread(candidate.Id);
            if (!ThreadCloser.Close(stream, Guid.Empty, now))
                continue;

            session.Store(ThreadDeletions.New(candidate.Id, room.OrgId, room.Id, Guid.Empty, now, clearWorkspace: false));
            outgoing.Add(new DeleteThread(candidate.Id));
            closedThreadIds.Add(candidate.Id);
            closedCount++;

            if (closedCount >= SweepRoomChatRetention.MaxThreadsPerPass)
            {
                outgoing.Add(new SweepRoomChatRetention(room.Id, m.Occurrence));
                return outgoing;
            }
        }

        // Mode B: prune at most one open stream's bounded batch per delivery.
        var remaining = openThreads.Where(t => !closedThreadIds.Contains(t.Id)).ToList();
        for (var i = 0; i < remaining.Count; i++)
        {
            var threadId = remaining[i].Id;
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
            if (stream.Aggregate is not { Closed: false } locked)
                continue;

            var plan = await MartenConversationReader.PlanRetentionPruneAsync(
                session,
                locked,
                cutoff,
                SweepRoomChatRetention.MaxMessagesPerPass,
                ct);
            if (plan.IsEmpty)
                continue;

            var expiredMessageIds = plan.PrunableMessages.Select(msg => msg.Id).ToArray();
            var expiredTurnIds = plan.ExpiredTurnIds.ToArray();
            var invalidatedSummaryIds = plan.InvalidatedSummaryIds.ToArray();

            var attachmentsByMessage = new Dictionary<Guid, HashSet<string>>();
            foreach (var msg in plan.PrunableMessages)
            {
                if (msg.Attachments is not { Count: > 0 }) continue;
                var set = GetOrCreate(attachmentsByMessage, msg.Id);
                foreach (var att in msg.Attachments)
                {
                    if (!string.IsNullOrWhiteSpace(att.AttachmentId))
                        set.Add(att.AttachmentId);
                }
            }

            if (expiredMessageIds.Length > 0)
            {
                var boundAttachments = await session.Query<ChatAttachment>()
                    .Where(a => a.ThreadId == threadId && a.MessageId != null && a.MessageId.Value.IsOneOf(expiredMessageIds))
                    .Select(a => new { a.Id, a.MessageId })
                    .ToListAsync(ct);
                foreach (var att in boundAttachments)
                {
                    if (att.MessageId is { } msgId && !string.IsNullOrWhiteSpace(att.Id))
                        GetOrCreate(attachmentsByMessage, msgId).Add(att.Id);
                }
            }

            foreach (var msg in plan.PrunableMessages)
                stream.AppendOne(new MessageDeleted(msg.Id, threadId, room.Id, room.OrgId, Guid.Empty, now));

            if (expiredMessageIds.Length > 0)
            {
                session.DeleteWhere<ChatAttachment>(a => a.ThreadId == threadId && a.MessageId != null && a.MessageId.Value.IsOneOf(expiredMessageIds));
                session.DeleteWhere<Meshstead.Delivery.Delivery>(d => d.ThreadId == threadId && d.MessageId != null && d.MessageId.Value.IsOneOf(expiredMessageIds));

                if (locked.LastMessageId is { } lastId && expiredMessageIds.Contains(lastId))
                {
                    var latest = await MartenConversationReader.LatestSurvivingMessageAsync(session, threadId, expiredMessageIds, ct);
                    stream.AppendOne(new ThreadRetentionHeadReset(latest.MessageId, latest.At));
                }
            }

            session.DeleteWhere<ChannelMessageLink>(l => l.ThreadId == threadId && l.CreatedAt <= cutoff);
            session.DeleteWhere<EgressApprovalRequest>(r => r.ThreadId == threadId && r.Status != EgressApprovalStatus.Pending && r.CreatedAt <= cutoff);
            session.DeleteWhere<NetworkUse>(n => n.ThreadId == threadId && n.ClosedAt <= cutoff);

            IReadOnlyList<string> chatArtifactIds = [];
            if (expiredTurnIds.Length > 0)
            {
                var turns = await session.LoadManyAsync<TurnRecord>(ct, expiredTurnIds);
                foreach (var turn in turns)
                {
                    turn.SteeringNotes.Clear();
                    turn.LastAdvisorGuidance = null;
                    turn.Checklist.Clear();
                    turn.PassReason = null;
                    turn.OpenCalls.Clear();
                    turn.Allowances = [];
                    session.Store(turn);
                }

                if (locked.ActiveChecklists.Count > 0)
                {
                    var expiredTurnByAgent = new Dictionary<string, Guid>(StringComparer.Ordinal);
                    foreach (var turn in turns)
                    {
                        if (!string.IsNullOrEmpty(turn.Agent) && !expiredTurnByAgent.ContainsKey(turn.Agent))
                            expiredTurnByAgent[turn.Agent] = turn.Id;
                    }

                    var candidateAgents = locked.ActiveChecklists.Keys
                        .Where(expiredTurnByAgent.ContainsKey)
                        .ToList();
                    if (candidateAgents.Count > 0)
                    {
                        var candidateAgentArray = candidateAgents.ToArray();
                        var remainingTurns = await session.Query<TurnRecord>()
                            .Where(t => t.ThreadId == threadId
                                && t.Agent.IsOneOf(candidateAgentArray)
                                && !t.Id.IsOneOf(expiredTurnIds))
                            .ToListAsync(ct);

                        var agentsToKeep = remainingTurns
                            .Where(t => t.Checklist.Count > 0
                                || t.Status is TurnStatus.Queued or TurnStatus.Started or TurnStatus.AwaitingApproval)
                            .Select(t => t.Agent)
                            .ToHashSet(StringComparer.Ordinal);

                        foreach (var agent in candidateAgents)
                        {
                            if (!agentsToKeep.Contains(agent))
                                stream.AppendOne(new TurnChecklistUpdated(expiredTurnByAgent[agent], agent, [], now, null));
                        }
                    }
                }

                chatArtifactIds = await ChatArtifactStore.ListIdsForTurnsAsync(session, threadId, expiredTurnIds, ct);
                session.DeleteWhere<ChatArtifact>(a => a.ThreadId == threadId && a.TurnId.IsOneOf(expiredTurnIds));
                session.DeleteWhere<TurnStepRecord>(s => s.ThreadId == threadId && s.TurnId.IsOneOf(expiredTurnIds));
                session.DeleteWhere<TurnLeaseRecord>(l => l.ThreadId == threadId && l.Id.IsOneOf(expiredTurnIds));
                session.DeleteWhere<ChannelApprovalAction>(a => a.ThreadId == threadId && a.TurnId.IsOneOf(expiredTurnIds));
                session.DeleteWhere<VaultRequest>(v => v.ThreadId == threadId && v.Status != VaultRequestStatus.Pending && (v.TurnId.IsOneOf(expiredTurnIds) || v.CreatedAt <= cutoff));
                session.DeleteWhere<AdminConfigRequest>(r => r.ThreadId == threadId && r.Status != AdminConfigRequestStatus.Pending && (r.TurnId.IsOneOf(expiredTurnIds) || r.CreatedAt <= cutoff));
                session.DeleteWhere<MailCalConfigRequest>(r => r.ThreadId == threadId && r.Status != MailCalConfigRequestStatus.Pending && (r.TurnId.IsOneOf(expiredTurnIds) || r.CreatedAt <= cutoff));
                session.DeleteWhere<Artifact>(a => a.ThreadId == threadId && a.CreatedInTurn.IsOneOf(expiredTurnIds));

                foreach (var tid in expiredTurnIds)
                {
                    var prefix = $"{tid:N}:";
                    session.DeleteWhere<ToolRun>(r => r.Id.StartsWith(prefix));
                    session.DeleteWhere<Artifact>(a => a.ThreadId == null && a.Id.StartsWith(prefix));
                }

                var expiredSubagentRunIds = await ThreadActivityReader.TerminalSubagentRunIdsForTurnsAsync(session, threadId, expiredTurnIds, ct);
                if (expiredSubagentRunIds.Count > 0)
                {
                    var subIds = expiredSubagentRunIds.ToArray();
                    session.DeleteWhere<SubagentStepRecord>(s => s.RunId.IsOneOf(subIds));
                    session.DeleteWhere<SubagentRun>(r => r.Id.IsOneOf(subIds));
                }
            }

            if (invalidatedSummaryIds.Length > 0)
                session.DeleteWhere<ThreadSummaryRecord>(s => s.ThreadId == threadId && s.Id.IsOneOf(invalidatedSummaryIds));

            if (expiredMessageIds.Length > 0)
            {
                var citingMemories = await LearnedStore.ListCitingMessagesForThreadAsync(session, threadId, expiredMessageIds, ct);
                foreach (var memory in citingMemories)
                    await LearnedStore.ForgetAsync(session, memory, now, ct);

                session.DeleteWhere<ForgottenSource>(f => f.ThreadId == threadId && (f.At <= cutoff || f.MessageId.IsOneOf(expiredMessageIds)));

                if (citingMemories.Count > 0)
                {
                    var extConfig = await session.LoadAsync<ExternalMemoryConfig>(room.OrgId, ct);
                    if (extConfig is { ProviderKind: not ExternalMemoryProviderKind.None })
                    {
                        var orgSnap = await snapshots.GetAsync(new OrgId(room.OrgId), ct);
                        var audienceGroups = ExternalMemoryBankResolver.CommonGroupIds(
                            room.People.Select(p => new PersonId(p)).ToHashSet(),
                            orgSnap);

                        foreach (var group in citingMemories.GroupBy(r => (r.Home, r.Agent)))
                        {
                            var target = ExternalMemoryBankResolver.ResolveTarget(
                                room.OrgId,
                                group.Key.Home,
                                group.Key.Agent,
                                audienceGroups);
                            if (target is null) continue;
                            outgoing.Add(new ForgetExternalMemory(
                                room.OrgId,
                                target.ScopeKey,
                                [.. group.Select(r => ExternalMemoryDocumentId.ForLearned(r.Id))],
                                AgentId: target.AgentId,
                                PersonId: target.PersonId,
                                RoomId: target.RoomId,
                                IsPrivateChat: target.IsPrivateChat,
                                SharedAgentMemory: target.SharedAgentMemory,
                                ExcludePrivateWritesFromShared: target.ExcludePrivateWritesFromShared,
                                AudienceGroupIds: target.AudienceGroupIds));
                        }
                    }
                }
            }

            foreach (var msg in plan.PrunableMessages)
            {
                List<string>? attachmentIds = attachmentsByMessage.TryGetValue(msg.Id, out var set) && set.Count > 0
                    ? [.. set]
                    : null;
                outgoing.Add(new BroadcastMessageDeleted(msg.Id, threadId, room.Id, room.OrgId, msg.Scope, attachmentIds));
            }

            var blobIds = chatArtifactIds
                .Concat(plan.StepBlobIds)
                .Concat(plan.McpBundleBlobIds)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal);
            foreach (var blobId in blobIds)
                outgoing.Add(new DeleteAttachmentBlob(threadId, blobId));

            outgoing.Add(new RedactThreadRetentionBatch(
                threadId,
                [.. expiredMessageIds],
                [.. expiredTurnIds],
                [.. invalidatedSummaryIds]));

            var hasMoreInThread = plan.PrunableMessages.Count == SweepRoomChatRetention.MaxMessagesPerPass;
            var hasUninspectedThreads = i < remaining.Count - 1;
            if (hasMoreInThread || hasUninspectedThreads)
                outgoing.Add(new SweepRoomChatRetention(room.Id, m.Occurrence));

            return outgoing;
        }

        return outgoing;
    }

    private static bool IsMainThread(Room room, Guid threadId) =>
        threadId == room.MainThreadId
        || (room.Kind is RoomKind.Shared or RoomKind.Direct && threadId == Room.MainThreadIdFor(room.Id));

    private static bool HasOpenTurnState(ConversationThread thread) =>
        thread.ActiveTurn is not null
        || thread.ParkedTurns.Count > 0
        || thread.PendingApprovals.Count > 0
        || thread.Waiting.Count > 0
        || thread.PendingRequiredTurns.Count > 0;

    private static Task<bool> HasActiveWorkCardAsync(IQuerySession session, Guid orgId, Guid threadId, CancellationToken ct) =>
        session.Query<WorkCard>().AnyAsync(
            c => c.OrgId == orgId
                && c.LinkedThreadId == threadId
                && (c.Column != CardColumn.Done
                    || c.DispatchStatus == CardDispatchStatus.Queued
                    || c.DispatchStatus == CardDispatchStatus.Running
                    || c.DispatchStatus == CardDispatchStatus.WaitingApproval
                    || c.DispatchStatus == CardDispatchStatus.WaitingSubagents),
            ct);

    private static HashSet<string> GetOrCreate(Dictionary<Guid, HashSet<string>> map, Guid key)
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            map[key] = set;
        }
        return set;
    }
}
