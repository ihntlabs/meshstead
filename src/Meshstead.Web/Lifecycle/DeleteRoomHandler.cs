using Marten;
using Marten.Patching;
using Meshstead.Apps;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Egress;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;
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
    /// In the catch around <see cref="Handle"/> and the commit and outbox flush that follow it: whatever fails (a read, the
    /// chat's lock, the commit, the record's version check, a cancellation) is logged as the room's id, the attempt and the
    /// exception's type, and rethrown as <see cref="RoomEraseFailedException"/>, because the underlying message can hold a
    /// statement's text. It must throw: an <c>OnException</c> that returns normally swallows the failure, the message is
    /// acknowledged with the room half-erased and nothing left to retry it, and the messages of the commit that failed are
    /// sent all the same (Wolverine clears them only for a failure it sees). What it throws (the id only) is what the retry
    /// policy in <see cref="Configure"/> sees and stores.
    /// </summary>
    public static void OnException(Exception e, DeleteRoom m, Envelope envelope, ILogger<DeleteRoom> log) =>
        throw Failed(m.RoomId, envelope, log, e);

    /// <summary>
    /// One step of the erase per delivery, each safe to repeat; a record that is not there means this room was never asked to go.
    /// <list type="number">
    /// <item>A chat of the room, if any is left: close it and store its <see cref="ThreadDeletion"/> (<see cref="RoomDeletion.RequestedBy"/>
    /// asked), and send <see cref="DeleteThread"/>, in one commit; or, when it is closed already (by its own delete, or by this
    /// one before), send <see cref="DeleteThread"/> again, and <see cref="DeleteRoom"/> again later in case that chat's erase
    /// finished with the room not yet marked. Then stop: when the chat's erase is done it sends <see cref="DeleteRoom"/> again
    /// (<see cref="DeleteThreadHandler"/>), so the chats go one at a time and a failed one is tried again before the next.</item>
    /// <item>With no chat left, one commit: the room's shared lists, its workspaces' checkpoint records, its network use, its notices,
    /// and each standing rule whose target is the room (the rule's stream and its snapshot: it can apply to nothing now), the
    /// counts and <see cref="RoomDeletion.CompletedAt"/> on the record, and last the <see cref="Room"/> itself, so that a delivery
    /// that fails anywhere above still finds the room and so the chats it has left. In the same commit,
    /// <see cref="RemoveWorkspace"/> (sent again with the sweep, for an empty workspace a racing usage call may have made) and
    /// a <see cref="DeleteRoom"/> for the sweep: a chat started on a read of the room from before it went commits whenever
    /// it likes, and the sweep takes it with the rest.</item>
    /// </list>
    /// What the second step is about to delete is read first, and the room's chats are looked for again after that, in the
    /// same session as the commit: a chat that appeared since the first look is closed and erased instead, and the step is
    /// done from the start when its erase is. Each step's changes are staged for the one commit Wolverine makes after this
    /// returns, and its messages are returned, so Wolverine puts them in that commit's outbox: a commit that fails sends none
    /// of them. Failures are redacted by <see cref="OnException"/>.
    /// </summary>
    public static async Task<OutgoingMessages> Handle(DeleteRoom m, IDocumentSession session, TimeProvider clock,
        CheckpointStore checkpoints, Preview.PreviewSessionStore previews, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var roomId = m.RoomId;
        var deletion = await session.LoadAsync<RoomDeletion>(roomId, ct);
        if (deletion is null) return [];

        if (await NextChatAsync(session, roomId, ct) is { } chat) return await RetireAsync(chat, deletion, session, clock, ct);

        var scope = Scope.Room(new RoomId(roomId)).ToString();
        var batch = session.CreateBatchQuery();
        var roomRead = batch.Load<Room>(roomId);
        var rulesRead = batch.Query<StandingApprovalRule>().Where(r => r.OrgId == deletion.OrgId && r.Target == scope).ToList();
        var listsRead = ListStore.CountInScopeAsync(batch, scope);
        var boardsRead = batch.Query<WorkBoard>().Where(b => b.OrgId == deletion.OrgId && (b.RoomId == roomId || b.WorkflowRoomId == roomId)).ToList();
        var extConfigRead = batch.Load<ExternalMemoryConfig>(deletion.OrgId);
        await batch.Execute(ct);

        var room = await roomRead;
        var rules = await rulesRead;
        var lists = (int)await listsRead;
        var boards = await boardsRead;
        var extConfig = await extConfigRead;

        if (await NextChatAsync(session, roomId, ct) is { } late) return await RetireAsync(late, deletion, session, clock, ct);

        var hasExternalMemory = extConfig is { ProviderKind: not ExternalMemoryProviderKind.None };
        IReadOnlyList<Guid> externalNoteIds = [];
        IReadOnlyList<LearnedMemory> externalLearnedRows = [];
        if (hasExternalMemory)
        {
            externalNoteIds = await MemoryStore.IdsInScopeAsync(session, deletion.OrgId, scope, ct);
            externalLearnedRows = await LearnedStore.ListForHomeEraseAsync(session, deletion.OrgId, scope, ct);
        }

        // On the sweep too: a skill or learned memory saved as the room went is found by its reach/home.
        Meshstead.Skills.SkillStore.EraseRoom(session, roomId);
        Meshstead.Memories.LearnedStore.EraseHome(session, deletion.OrgId, scope);
        // A sweep that finds the room, its record and its chats all gone has nothing left to do.
        var firstTime = deletion.CompletedAt is null;
        if (!firstTime && room is null) return [];

        session.DeleteWhere<SharedList>(l => l.Scope == scope);
        session.DeleteWhere<Meshstead.Memories.Memory>(x => x.OrgId == deletion.OrgId && x.Scope == scope);
        // The room's workspaces go whole: their checkpoints' records and their baselines, in one statement, in this unit of work.
        checkpoints.DeleteCheckpointsOfRoom(session, roomId);
        session.DeleteWhere<NetworkUse>(n => n.RoomId == roomId);
        session.DeleteWhere<RoomNotice>(n => n.RoomId == roomId);
        session.DeleteWhere<RoomNotificationPref>(p => p.RoomId == roomId);
        WorkspaceBindingStore.DeleteForRoom(session, deletion.OrgId, roomId);
        session.DeleteWhere<ChannelTopicLink>(t => t.OrgId == deletion.OrgId && t.RoomId == roomId);
        session.Patch<MeshsteadApp>(a => a.OrgId == deletion.OrgId && a.SourceRoomId == roomId)
            .Delete(a => a.SourceRoomId!);
        var now = clock.GetUtcNow();
        foreach (var board in boards)
        {
            var changed = false;
            if (board.RoomId == roomId && !board.Archived)
            {
                board.Archived = true;
                board.LiveNameKey = $"{board.NameKey}|{board.Id:N}";
                changed = true;
            }
            if (board.WorkflowRoomId == roomId)
            {
                board.WorkflowRoomId = null;
                changed = true;
            }
            if (changed)
            {
                board.UpdatedAt = now;
                session.Update(board);
            }
        }
        foreach (var rule in rules)
        {
            session.Events.TombstoneStream(rule.Id);
            session.Delete<StandingApprovalRule>(rule.Id);
        }
        var workspaces = new List<string> { WorkspaceKey.ForRoom(roomId) };
        if (room is not null)
        {
            workspaces.AddRange(room.Agents.Concat(room.FormerAgents)
                .Distinct(StringComparer.Ordinal)
                .Select(a => WorkspaceKey.ForRoom(roomId, a)));
        }
        var messages = new OutgoingMessages();
        if (hasExternalMemory && (firstTime || externalNoteIds.Count > 0 || externalLearnedRows.Count > 0))
        {
            var orgSnap = await snapshots.GetAsync(new OrgId(deletion.OrgId), ct);
            var audienceGroups = room is null
                ? new HashSet<Guid>()
                : ExternalMemoryBankResolver.CommonGroupIds(room.People.Select(p => new PersonId(p)).ToHashSet(), orgSnap);
            var docIds = externalNoteIds.Select(ExternalMemoryDocumentId.ForNote)
                .Concat(externalLearnedRows.Select(r => ExternalMemoryDocumentId.ForLearned(r.Id)))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            messages.Add(new ForgetExternalMemory(
                deletion.OrgId,
                ExternalMemoryScopeKey.ForRoom(deletion.OrgId, roomId),
                docIds,
                RoomId: roomId,
                IsPrivateChat: false,
                AudienceGroupIds: [.. audienceGroups],
                DeleteEntireBank: firstTime));
        }
        foreach (var ws in workspaces)
        {
            session.DeleteWhere<WorkspaceEgressGrant>(g => g.OrgId == deletion.OrgId && g.WorkspaceKey == ws);
            previews.RevokeForWorkspace(ws);
            messages.Add(new RemoveWorkspace(ws));
        }
        if (firstTime)
        {
            deletion.Lists = lists;
            deletion.StandingApprovals = rules.Count;
            deletion.CompletedAt = clock.GetUtcNow();
            // In the session that loaded it above, so the store is version-checked: a step that read the record before another
            // closing step, or a re-send (DeleteRoomEndpoint, ResentAt), committed loses its whole commit and is tried again.
            session.Store(deletion);
            foreach (var ws in workspaces) messages.Add(new RemoveWorkspace(ws).DelayedFor(DeleteThreadHandler.SweepDelay));
            messages.Add(new DeleteRoom(roomId).DelayedFor(DeleteThreadHandler.SweepDelay));
        }
        session.Delete<Room>(roomId);
        return messages;
    }

    /// <summary>A chat of the room, closed or not, or null when none is left (a chat is gone from here when its erase has committed).</summary>
    private static async Task<ConversationThread?> NextChatAsync(IQuerySession session, Guid roomId, CancellationToken ct) =>
        (await session.Query<ConversationThread>().Where(t => t.RoomId == roomId).Take(1).ToListAsync(ct)).FirstOrDefault();

    /// <summary>
    /// Closes <paramref name="chat"/> under its lock, if it is not closed already, and stores its <see cref="ThreadDeletion"/>
    /// when no delete of its own made one; then returns <see cref="DeleteThread"/>, which is safe to send again. A chat closed
    /// already may have its erase still to finish with the room marked after that erase began, so <see cref="DeleteRoom"/> is
    /// also returned, for later.
    /// </summary>
    private static async Task<OutgoingMessages> RetireAsync(ConversationThread chat, RoomDeletion deletion, IDocumentSession session,
        TimeProvider clock, CancellationToken ct)
    {
        // The chat's lock before its record is read, held until the commit Wolverine makes after this returns. The chat's own
        // delete (DeleteThreadEndpoint) is the other writer that creates a ThreadDeletion, under the same lock, and re-reads
        // under it; reading the record only under the lock is what keeps this store from writing over the record that delete
        // inserted.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(chat.Id, ct);
        var now = clock.GetUtcNow();
        var closedNow = ThreadCloser.Close(stream, deletion.RequestedBy, now);
        var own = closedNow ? null : await session.LoadAsync<ThreadDeletion>(chat.Id, ct);
        if (closedNow || own is null)
            session.Store(ThreadDeletions.New(chat.Id, deletion.OrgId, deletion.Id, deletion.RequestedBy, now, clearWorkspace: false));
        var messages = new OutgoingMessages { new DeleteThread(chat.Id) };
        // After the room's own erase is done, a chat found here is a late one, and its erase will not come back to the room: look again.
        if (!closedNow || deletion.CompletedAt is not null) messages.Add(new DeleteRoom(deletion.Id).DelayedFor(DeleteThreadHandler.SweepDelay));
        return messages;
    }

    /// <summary>Logs a failed step as the room's id, the attempt and the exception's type only, and gives the exception to throw.</summary>
    private static RoomEraseFailedException Failed(Guid roomId, Envelope envelope, ILogger log, Exception e)
    {
        log.LogWarning("Erasing deleted room {RoomId} failed on attempt {Attempt}: {ExceptionType}", roomId, envelope.Attempts, e.GetType().FullName);
        return new RoomEraseFailedException(roomId);
    }
}
