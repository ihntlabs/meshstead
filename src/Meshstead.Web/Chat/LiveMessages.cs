using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Microsoft.AspNetCore.SignalR;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Chat;

// Every local queue is durable, so these are stored by name until handled: each carries a versioned alias, so renaming
// or moving the type does not strand one already queued.

/// <summary>A thread's listening agents changed (engaged, sent away, idle, drift).</summary>
[MessageIdentity("meshstead.thread.engagement-changed.v1")]
public sealed record EngagementChanged(Guid ThreadId);

/// <summary>Published when a room's people change, so removed people's connections leave its threads.</summary>
[MessageIdentity("meshstead.room.people-changed.v1")]
public sealed record RoomPeopleChanged(Guid RoomId, List<Guid> Removed);

/// <summary>
/// Tells the thread's connections about a person's message. The message is loaded by id (<c>MessageId</c>); one that is gone
/// by the time this runs (its chat deleted) is told to no one. One thread's broadcasts run one at a time, in the order they were
/// sent, on their own partitioned queues (<see cref="Queue"/>, Program.cs), so two quick posts reach a page in the order they
/// were posted; other threads' run beside them.
/// </summary>
public static class BroadcastMessageHandler
{
    /// <summary>The base name of the partitioned local queues (<c>broadcast1</c> to <c>broadcast4</c>) broadcasts go to.</summary>
    public const string Queue = "broadcast";

    /// <summary>How many queues the broadcasts are partitioned over; each runs one lane per group of threads (five).</summary>
    public const int Queues = 4;

    public static Task Handle(BroadcastMessage m, [Entity("MessageId", Required = false)] MessageRecord? record, ITurnNotifier notifier) =>
        record is null ? Task.CompletedTask : notifier.MessagePosted(record);
}

/// <summary>
/// People left a room: their connections leave its threads, and every approval they were waiting on there is
/// declined at once ("owner-left") rather than left to lapse a day later. It reads through the handler's own session, so
/// the declines go out through the Marten outbox, after a commit that has nothing staged.
/// </summary>
public static class RoomPeopleChangedHandler
{
    public static async Task<OutgoingMessages> Handle(RoomPeopleChanged m, IDocumentSession q, ConnectionRegistry registry, IHubContext<ChatHub> hub, RoomMembershipCache membership, Preview.PreviewSessionStore previews, CancellationToken ct)
    {
        // First, so deltas stop at once; the connections below are dropped from the groups right after.
        membership.Evict(m.RoomId);
        previews.RevokeForRoom(m.RoomId, m.Removed);
        var threads = await q.Query<ConversationThread>().Where(t => t.RoomId == m.RoomId).ToListAsync(ct);

        foreach (var person in m.Removed)
        foreach (var connection in registry.ConnectionsOf(new PersonId(person)))
        foreach (var thread in threads)
        {
            registry.Leave(connection, thread.Id);
            await hub.Groups.RemoveFromGroupAsync(connection, ChatHub.Group(thread.Id), ct);
        }

        // The handler checks again, under the thread lock, that the owner really is gone.
        var expire = new OutgoingMessages();
        foreach (var thread in threads)
        foreach (var approval in thread.PendingApprovals.Values.Where(a => m.Removed.Contains(a.Owner)))
            expire.Add(new ExpireApproval(thread.Id, approval.TurnId, approval.CallId, Approvals.OwnerLeftReason));
        return expire;
    }
}

/// <summary>
/// A room or a chat changed in a way open pages must re-read: <c>roomChanged</c>, <c>roomDeleted</c> or <c>threadDeleted</c>,
/// sent after the commit to every connection of each listed person. Ids only; each page re-reads through its own gate.
/// </summary>
[MessageIdentity("meshstead.lifecycle.notice.v1")]
public sealed record LifecycleNotice(string Event, Guid RoomId, Guid? ThreadId, List<Guid> People)
{
    /// <summary>The room changed: told to everyone in it before (<paramref name="before"/>) and now, and its owner.</summary>
    public static LifecycleNotice RoomChanged(Room room, IEnumerable<Guid> before) =>
        new(HubRoomNotifier.RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, before));

    /// <summary>The room is being deleted: told to everyone in it and its owner.</summary>
    public static LifecycleNotice RoomDeleted(Room room) =>
        new(HubRoomNotifier.RoomDeleted, room.Id, null, HubRoomNotifier.Audience(room, room.People));

    /// <summary>A chat of the room was deleted: told to the room's people.</summary>
    public static LifecycleNotice ThreadDeleted(Room room, Guid threadId) =>
        new(HubRoomNotifier.ThreadDeleted, room.Id, threadId, [.. room.People]);

    /// <summary>A chat's recording state changed: told to the room's people.</summary>
    public static LifecycleNotice ThreadChanged(Room room, Guid threadId) =>
        new(HubRoomNotifier.ThreadChanged, room.Id, threadId, [.. room.People]);
}

public static class LifecycleNoticeHandler
{
    public static Task Handle(LifecycleNotice m, HubRoomNotifier notifier) => notifier.Send(m);
}

/// <summary>Something was remembered in a chat: told to the room's people as a chat change (no hub event of its own), so its line is re-read.</summary>
public static class MemoryAddedHandler
{
    public static OutgoingMessages Handle(
        Meshstead.Messages.MemoryAdded m,
        [Entity("RoomId", Required = false)] Room? room) =>
        room is null ? [] : [LifecycleNotice.ThreadChanged(room, m.ThreadId)];
}

/// <summary>Someone other than its owner took back a standing rule: its owner's open pages are told, after the commit.</summary>
[MessageIdentity("meshstead.standing-approval.taken-back.v1")]
public sealed record StandingApprovalTakenBackNotice(Guid Owner, Guid RuleId);

public static class StandingApprovalTakenBackNoticeHandler
{
    public static Task Handle(StandingApprovalTakenBackNotice m, ITurnNotifier notifier) => notifier.StandingApprovalTakenBack(m.Owner, m.RuleId);
}

public static class EngagementChangedHandler
{
    public static Task Handle(EngagementChanged m, HubTurnNotifier hub) => hub.ListeningChanged(m.ThreadId);
}

public static class ThreadActivityChangedNoticeHandler
{
    public static Task Handle(Meshstead.Messages.ThreadActivityChangedNotice m, IThreadActivityNotifier notifier, CancellationToken ct) =>
        notifier.ActivityChangedAsync(m.ThreadId, m.RoomId, ct);
}

/// <summary>Tells the turn's pinned audience currently in the thread about a mid-turn steering note.</summary>
[MessageIdentity("meshstead.turn.steered.v1")]
public sealed record BroadcastTurnSteered(
    Guid ThreadId,
    Guid RoomId,
    Guid TurnId,
    Guid By,
    string ByName,
    string Text,
    DateTimeOffset At,
    List<Guid>? Audience);

public static class BroadcastTurnSteeredHandler
{
    public static Task Handle(BroadcastTurnSteered m, HubTurnNotifier hub) => hub.TurnSteered(m);
}

/// <summary>Tells the thread's connections that a message was edited.</summary>
[MessageIdentity("meshstead.message.edited.v1")]
public sealed record BroadcastMessageEdited(Guid MessageId, Guid ThreadId) : Meshstead.Messages.IThreadBroadcast;

public static class BroadcastMessageEditedHandler
{
    public static Task Handle(BroadcastMessageEdited m, [Entity("MessageId", Required = false)] MessageRecord? record, HubTurnNotifier hub) =>
        record is null ? Task.CompletedTask : hub.MessageEdited(record);
}

/// <summary>Tells the thread's connections that a message was deleted and removes its attachment files.</summary>
[MessageIdentity("meshstead.message.deleted.v1")]
public sealed record BroadcastMessageDeleted(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    string Scope,
    List<string>? AttachmentIds = null) : Meshstead.Messages.IThreadBroadcast;

public static class BroadcastMessageDeletedHandler
{
    public static async Task<OutgoingMessages> Handle(BroadcastMessageDeleted m, HubTurnNotifier hub)
    {
        var outgoing = new OutgoingMessages();
        if (m.AttachmentIds is { Count: > 0 })
        {
            foreach (var attachmentId in m.AttachmentIds)
                outgoing.Add(new DeleteAttachmentBlob(m.ThreadId, attachmentId));
        }
        await hub.MessageDeleted(m);
        return outgoing;
    }
}

public static class BroadcastMessageReactionsChangedHandler
{
    public static Task Handle(Meshstead.Messages.BroadcastMessageReactionsChanged m, [Entity("MessageId", Required = false)] MessageRecord? record, HubTurnNotifier hub) =>
        record is null ? Task.CompletedTask : hub.MessageReactionsChanged(record);
}

/// <summary>Tells the thread's connections that an agent reply was superseded by regenerate or edit-and-resend.</summary>
[MessageIdentity("meshstead.message.superseded.v1")]
public sealed record BroadcastMessageSuperseded(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid OrgId,
    string Scope,
    SupersedeKind Kind,
    Guid? ReplacementTurnId = null) : Meshstead.Messages.IThreadBroadcast;

public static class BroadcastMessageSupersededHandler
{
    public static Task Handle(BroadcastMessageSuperseded m, HubTurnNotifier hub) =>
        hub.MessageSuperseded(m);
}

/// <summary>Deletes an orphaned thread blob folder left behind by a rolled-back branch commit.</summary>
[MessageIdentity("meshstead.chat.delete-orphan-thread-blobs.v1")]
public sealed record DeleteOrphanThreadBlobs(Guid ThreadId);

public static class DeleteOrphanThreadBlobsHandler
{
    public static readonly TimeSpan[] Retries =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    public static void Configure(HandlerChain chain) =>
        chain.OnException<IOException>()
            .Or<UnauthorizedAccessException>()
            .Or<HttpRequestException>()
            .ScheduleRetry(Retries);

    public static async Task HandleAsync(DeleteOrphanThreadBlobs m, IArtifactFileStore files, ILogger<DeleteOrphanThreadBlobs> logger)
    {
        await files.DeleteThreadAsync(m.ThreadId);
        logger.LogDebug("Deleted orphan thread blob folder for {ThreadId}", m.ThreadId);
    }
}
