using Marten;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>Erase a room that was made gone (its <see cref="RoomDeletion"/> says so). Safe to run again.</summary>
[MessageIdentity("meshstead.room.delete.v1")]
public sealed record DeleteRoom(Guid RoomId);

public static class DeleteRoomHandler
{
    /// <summary>The erase is tried again, from the start, as a chat's is: every step is safe to repeat.</summary>
    public static void Configure(HandlerChain chain) => DeleteThreadHandler.Configure(chain);

    /// <summary>
    /// One step of the erase per delivery, each safe to repeat; a record that is not there means this room was never asked to go.
    /// <list type="number">
    /// <item>A chat of the room, if any is left: close it and store its <see cref="ThreadDeletion"/> (<see cref="RoomDeletion.RequestedBy"/>
    /// asked), and send <see cref="DeleteThread"/>, in one commit; or, when it is closed already (by its own delete, or by this
    /// one before), send <see cref="DeleteThread"/> again, and <see cref="DeleteRoom"/> again later in case that chat's erase
    /// finished with the room not yet marked. Then stop: when the chat's erase is done it sends <see cref="DeleteRoom"/> again
    /// (<see cref="DeleteThreadHandler"/>), so the chats go one at a time and a failed one is tried again before the next.</item>
    /// <item>With no chat left, one commit: the room's shared lists, its workspace's taint and checkpoint records, its notices,
    /// and each standing rule whose target is the room (the rule's stream and its snapshot: it can apply to nothing now), the
    /// counts and <see cref="RoomDeletion.CompletedAt"/> on the record, and last the <see cref="Room"/> itself, so that a delivery
    /// that fails anywhere above still finds the room and so the chats it has left. In the same commit,
    /// <see cref="RemoveWorkspace"/> (sent again with the sweep, for an empty workspace a racing usage call may have made) and
    /// a <see cref="DeleteRoom"/> for the sweep: a chat started on a read of the room from before it went commits whenever
    /// it likes, and the sweep takes it with the rest.</item>
    /// </list>
    /// What the second step is about to delete is read first, and the room's chats are looked for again after that, in the
    /// same session as the commit: a chat that appeared since the first look is closed and erased instead, and the step is
    /// done from the start when its erase is. The messages are published through <paramref name="bus"/> before each commit, so
    /// they go in its outbox: a commit that fails sends none of them.
    /// <para>
    /// Whatever fails is logged as the room's id, the attempt and the exception's type, and rethrown as
    /// <see cref="RoomEraseFailedException"/>: the underlying message can hold a file path or a statement's text.
    /// </para>
    /// </summary>
    public static async Task Handle(DeleteRoom m, IDocumentSession session, IConversationReader reader, IMessageBus bus, TimeProvider clock,
        Envelope envelope, ILogger<DeleteRoom> log, CancellationToken ct)
    {
        try
        {
            await EraseAsync(m.RoomId, session, reader, bus, clock, ct);
        }
        catch (Exception e)
        {
            log.LogWarning("Erasing deleted room {RoomId} failed on attempt {Attempt}: {ExceptionType}", m.RoomId, envelope.Attempts, e.GetType().FullName);
            throw new RoomEraseFailedException(m.RoomId);
        }
    }

    private static async Task EraseAsync(Guid roomId, IDocumentSession session, IConversationReader reader, IMessageBus bus, TimeProvider clock,
        CancellationToken ct)
    {
        var deletion = await session.LoadAsync<RoomDeletion>(roomId, ct);
        if (deletion is null) return;

        if (await NextChatAsync(session, roomId, ct) is { } chat)
        {
            await RetireAsync(chat, deletion, session, reader, bus, clock, ct);
            return;
        }

        var room = await session.LoadAsync<Room>(roomId, ct);
        var scope = Scope.Room(new RoomId(roomId)).ToString();
        var workspace = WorkspaceKey.ForRoom(roomId);
        var rules = await session.Query<StandingApprovalRule>().Where(r => r.OrgId == deletion.OrgId && r.Target == scope).ToListAsync(ct);
        var lists = await ListStore.CountInScopeAsync(session, scope, ct);

        if (await NextChatAsync(session, roomId, ct) is { } late)
        {
            await RetireAsync(late, deletion, session, reader, bus, clock, ct);
            return;
        }

        // A sweep that finds the room, its record and its chats all gone has nothing left to do.
        var firstTime = deletion.CompletedAt is null;
        if (!firstTime && room is null) return;

        session.DeleteWhere<SharedList>(l => l.Scope == scope);
        session.Delete<WorkspaceTaint>(workspace);
        session.DeleteWhere<WorkspaceCheckpoint>(c => c.Workspace == workspace);
        session.DeleteWhere<RoomNotice>(n => n.RoomId == roomId);
        foreach (var rule in rules)
        {
            session.Events.TombstoneStream(rule.Id);
            session.Delete<StandingApprovalRule>(rule.Id);
        }
        if (firstTime)
        {
            deletion.Lists = lists;
            deletion.StandingApprovals = rules.Count;
            deletion.CompletedAt = clock.GetUtcNow();
            session.Store(deletion);
        }
        session.Delete<Room>(roomId);

        await bus.PublishAsync(new RemoveWorkspace(workspace));
        if (firstTime)
        {
            await bus.ScheduleAsync(new RemoveWorkspace(workspace), DeleteThreadHandler.SweepDelay);
            await bus.ScheduleAsync(new DeleteRoom(roomId), DeleteThreadHandler.SweepDelay);
        }
        // Commit inside the try, so a failure is logged redacted.
        await session.SaveChangesAsync(ct);
    }

    /// <summary>A chat of the room, closed or not, or null when none is left (a chat is gone from here when its erase has committed).</summary>
    private static async Task<ConversationThread?> NextChatAsync(IQuerySession session, Guid roomId, CancellationToken ct) =>
        (await session.Query<ConversationThread>().Where(t => t.RoomId == roomId).Take(1).ToListAsync(ct)).FirstOrDefault();

    /// <summary>
    /// Closes <paramref name="chat"/> under its lock, if it is not closed already, and stores its <see cref="ThreadDeletion"/>
    /// when no delete of its own made one; then sends <see cref="DeleteThread"/>, which is safe to send again. A chat closed
    /// already may have its erase still to finish with the room marked after that erase began, so <see cref="DeleteRoom"/> is
    /// also sent again later.
    /// </summary>
    private static async Task RetireAsync(ConversationThread chat, RoomDeletion deletion, IDocumentSession session, IConversationReader reader,
        IMessageBus bus, TimeProvider clock, CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(chat.Id, ct);
        var now = clock.GetUtcNow();
        var closedNow = ThreadCloser.Close(stream, deletion.RequestedBy, now);
        if (closedNow || await session.LoadAsync<ThreadDeletion>(chat.Id, ct) is null)
            session.Store(await ThreadDeletions.NewAsync(session, reader, chat.Id, deletion.OrgId, deletion.Id, deletion.RequestedBy, now,
                clearWorkspace: false, ct));
        await bus.PublishAsync(new DeleteThread(chat.Id));
        // After the room's own erase is done, a chat found here is a late one, and its erase will not come back to the room: look again.
        if (!closedNow || deletion.CompletedAt is not null) await bus.ScheduleAsync(new DeleteRoom(deletion.Id), DeleteThreadHandler.SweepDelay);
        // Commit inside the try, so a failure is logged redacted.
        await session.SaveChangesAsync(ct);
    }
}
