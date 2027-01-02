using Marten;
using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;

namespace Meshstead.Web.Chat;

public enum ThreadPostStatus { Posted, ThreadNotFound, InvalidAttachments }

public sealed record ThreadPostResult(ThreadPostStatus Status, Guid? MessageId, OutgoingMessages Cascade, int QueuedTurns);

/// <summary>
/// Authoritative shared message-posting helper used by both the Web API (<see cref="PostMessageEndpoint"/>)
/// and inbound channel adapters (e.g. Telegram) so addressing, engagement, and outbox cascades stay identical.
/// </summary>
public static class ThreadPosting
{
    public static async Task<(Guid? MessageId, OutgoingMessages Cascade, int QueuedTurns)> PostAsync(
        IDocumentSession session,
        Room room,
        Guid threadId,
        Person caller,
        string text,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        var result = await PostWithAttachmentsAsync(session, room, threadId, caller, text, attachmentIds: null, snapshots: null, clock, engagement, ct);
        return (result.MessageId, result.Cascade, result.QueuedTurns);
    }

    public static async Task<ThreadPostResult> PostWithAttachmentsAsync(
        IDocumentSession session,
        Room room,
        Guid threadId,
        Person caller,
        string text,
        IReadOnlyList<string>? attachmentIds,
        IOrgSnapshotSource? snapshots,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct,
        ReasoningEffort? reasoningEffort = null)
    {
        var org = attachmentIds is { Count: > 0 } && snapshots is not null
            ? await snapshots.GetAsync(new OrgId(room.OrgId), ct)
            : null;
        var names = await AuthorNames.LoadAsync(session, room.OrgId, ct);
        var accessibleAgents = await AccessibleRoomAgentsAsync(session, room, caller, ct);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread || thread.RoomId != room.Id)
            return new ThreadPostResult(ThreadPostStatus.ThreadNotFound, null, [], 0);

        var messageId = Guid.NewGuid();
        List<MessageAttachment>? messageAttachments = null;
        if (attachmentIds is { Count: > 0 })
        {
            if (org is null)
                return new ThreadPostResult(ThreadPostStatus.InvalidAttachments, null, [], 0);

            var loaded = (await session.LoadManyAsync<ChatAttachment>(ct, attachmentIds)).ToDictionary(a => a.Id, StringComparer.Ordinal);
            var actor = new PersonId(caller.Id);
            var resolved = new List<ChatAttachment>(attachmentIds.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var attachmentId in attachmentIds)
            {
                if (!seen.Add(attachmentId)
                    || !loaded.TryGetValue(attachmentId, out var attachment)
                    || !AttachmentAuthority.CanAttach(actor, attachment, thread, room, org))
                {
                    return new ThreadPostResult(ThreadPostStatus.InvalidAttachments, null, [], 0);
                }
                resolved.Add(attachment);
            }

            messageAttachments = new List<MessageAttachment>(resolved.Count);
            foreach (var attachment in resolved)
            {
                attachment.MessageId = messageId;
                session.Store(attachment);
                messageAttachments.Add(attachment.ToMessageAttachment());
            }
        }

        var now = clock.GetUtcNow();
        var events = new List<object>();
        var (_, cascade, queued) = AppendPost(events, thread, threadId, room, caller, text, names, now, engagement, messageId, messageAttachments, accessibleAgents, reasoningEffort);
        stream.AppendMany(events.ToArray());
        return new ThreadPostResult(ThreadPostStatus.Posted, messageId, cascade, queued);
    }

    internal static async Task<IReadOnlySet<string>?> AccessibleRoomAgentsAsync(
        IQuerySession session, Room room, Person caller, CancellationToken ct)
    {
        if (room.Agents.Count == 0) return null;
        var batch = session.CreateBatchQuery();
        var agentsRead = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == room.OrgId && a.ArchivedAt == null && room.Agents.Contains(a.Id))
            .ToList();
        var groupsRead = caller.Role == OrgRole.Admin
            ? null
            : batch.Query<OrgGroup>()
                .Where(g => g.OrgId == room.OrgId && g.Members.Contains(caller.Id))
                .Select(g => g.Id)
                .ToList();
        await batch.Execute(ct);
        var callerGroupIds = groupsRead is null
            ? (IReadOnlySet<Guid>)new HashSet<Guid>()
            : (await groupsRead).ToHashSet();
        return (await agentsRead)
            .Where(a => GroupAccess.CanAccessAgent(a, caller.Id, caller.Role, callerGroupIds))
            .Select(a => a.Id)
            .ToHashSet(StringComparer.Ordinal);
    }

    public static (Guid MessageId, OutgoingMessages Cascade, int QueuedTurns) AppendPost(
        IList<object> target,
        ConversationThread? thread,
        Guid threadId,
        Room room,
        Person caller,
        string text,
        AuthorNames names,
        DateTimeOffset now,
        EngagementSettings engagement,
        Guid? messageId = null,
        List<MessageAttachment>? messageAttachments = null,
        IReadOnlySet<string>? accessibleAgents = null,
        ReasoningEffort? reasoningEffort = null,
        bool? offRecord = null)
    {
        var resolvedMessageId = messageId ?? Guid.NewGuid();
        var posted = new MessagePosted(
            resolvedMessageId, threadId, room.Id, room.OrgId,
            AuthorKind.Person, caller.Id.ToString(), text,
            Scope.Room(new RoomId(room.Id)).ToString(),
            now, null, OffRecord: offRecord ?? thread?.OffRecord == true,
            Attachments: messageAttachments,
            ReasoningEffort: reasoningEffort);
        target.Add(posted);

        var agents = room.Agents
            .Where(a => accessibleAgents is null || accessibleAgents.Contains(a))
            .Select(a => new RoomAgent(a, names.Agent(a)))
            .ToList();
        var otherPeople = room.People.Where(p => p != caller.Id).Select(names.Person).ToList();
        var decision = Meshstead.Addressing.Addressing.Decide(
            text, room.Kind, agents, otherPeople, thread?.Engaged ?? new Dictionary<string, Engagement>(), now, engagement, dismissed: thread?.Dismissed);

        var cascade = new OutgoingMessages { new BroadcastMessage(posted.MessageId, threadId) };
        foreach (var ending in decision.Ended)
            target.Add(new AgentDisengaged(ending.Agent, ending.Reason, null, ending.At));
        foreach (var agent in decision.Engage)
            target.Add(new AgentEngaged(agent, caller.Id, posted.MessageId, now));
        foreach (var turn in decision.Turns)
        {
            target.Add(new TurnQueued(TurnIds.ForTrigger(posted.MessageId, turn.Agent).Value, turn.Agent, posted.MessageId, turn.Mode));
            var run = new RunTurn(threadId, posted.MessageId, turn.Agent, turn.Mode, turn.NamedPlainly, ReasoningEffort: reasoningEffort);
            if (turn.Mode == TurnMode.Optional && engagement.Debounce > TimeSpan.Zero)
                cascade.Add(run.DelayedFor(engagement.Debounce));
            else
                cascade.Add(run);
        }
        if (decision.Ended.Count > 0 || decision.Engage.Count > 0)
            cascade.Add(new EngagementChanged(threadId));

        if (room.Kind is RoomKind.Shared or RoomKind.Direct && room.People.Count > 1)
        {
            foreach (var recipientId in room.People)
            {
                if (recipientId == caller.Id) continue;
                var recipientName = names.Person(recipientId);
                var isMention = Meshstead.Addressing.Addressing.IsPersonMentioned(text, recipientName, agents, otherPeople);
                var kind = isMention ? DeliveryKind.PersonMention : DeliveryKind.PersonMessage;
                cascade.Add(new RequestDelivery(
                    room.OrgId,
                    recipientId,
                    room.Id,
                    threadId,
                    $"msg:{posted.MessageId:N}",
                    kind,
                    MessageId: posted.MessageId));
            }
        }

        return (posted.MessageId, cascade, decision.Turns.Count);
    }
}
