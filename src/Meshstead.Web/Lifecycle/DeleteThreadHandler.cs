using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>Erase a chat that was closed for deletion (its <see cref="ThreadDeletion"/> says so). Safe to run again.</summary>
[MessageIdentity("meshstead.thread.delete.v1")]
public sealed record DeleteThread(Guid ThreadId) : IThreadMessage;

public static class DeleteThreadHandler
{
    /// <summary>How long after the erase the sweep runs: past the longest a tool call can still be running (630 s).</summary>
    public static readonly TimeSpan SweepDelay = TimeSpan.FromSeconds(720);

    /// <summary>
    /// An erase that fails (the database busy, a lost race) is tried again later, from the start, as
    /// <see cref="WorkspaceRemoval.Retries"/> times it: the chat is already closed, so nothing can write to it meanwhile.
    /// The sweep is retried the same way. After the last, Wolverine moves the message, which carries only the thread's id, to
    /// the error queue and logs it.
    /// </summary>
    public static void Configure(HandlerChain chain) => chain.OnException<Exception>().ScheduleRetry(WorkspaceRemoval.Retries);

    /// <summary>
    /// Each step is safe to repeat. No record, or one already complete: nothing to do. Then the chat's files on the core's
    /// disk, while the database still says whose they are; then, in one commit, the erase (<see cref="ThreadEraser"/>), the
    /// record's <see cref="ThreadDeletion.CompletedAt"/>, a <see cref="RemoveCheckpointFiles"/> per workspace for the
    /// checkpoints' files (and each one's "before undo" copy), and, when the workspace was to go too, its taint, all its
    /// checkpoint records and <see cref="RemoveWorkspace"/> (sent again with the sweep, for an empty workspace a racing usage
    /// call may have made). The room's people are told, and the sweep is scheduled. A commit that fails leaves the record
    /// incomplete, and the next delivery starts again from the files.
    /// <para>
    /// No <c>SettleCheckpoint</c> is sent for the turns the close failed: settling measures a checkpoint's files for its undo
    /// card, and both the card's record and the files are deleted here.
    /// </para>
    /// </summary>
    public static async Task<OutgoingMessages> Handle(DeleteThread m, IDocumentSession session, IArtifactFileStore files, ThreadEraser eraser,
        TimeProvider clock, CancellationToken ct)
    {
        var deletion = await session.LoadAsync<ThreadDeletion>(m.ThreadId, ct);
        if (deletion is null or { CompletedAt: not null }) return [];

        await files.DeleteThreadAsync(m.ThreadId);
        var erased = await eraser.EraseAsync(session, m.ThreadId, ct);
        var room = await session.LoadAsync<Room>(deletion.RoomId, ct);

        deletion.CompletedAt = clock.GetUtcNow();
        session.Store(deletion);

        var outgoing = new OutgoingMessages();
        string? cleared = null;
        if (deletion.ClearedWorkspace && room is { Kind: RoomKind.Private })
        {
            cleared = Workspaces.OfRoom(room.Id, shared: false, room.People, room.Agents).Key;
            session.Delete<WorkspaceTaint>(cleared);
            session.DeleteWhere<WorkspaceCheckpoint>(c => c.Workspace == cleared);
            outgoing.Add(new RemoveWorkspace(cleared));
            outgoing.Add(new RemoveWorkspace(cleared).DelayedFor(SweepDelay));
        }
        // A workspace that goes whole takes its checkpoints with it.
        foreach (var workspace in erased.Checkpoints.Where(c => c.Workspace != cleared).GroupBy(c => c.Workspace))
            outgoing.Add(new RemoveCheckpointFiles(workspace.Key,
                [.. workspace.SelectMany(c => new[] { c.CheckpointId, CheckpointId.BeforeUndoOf(c.CheckpointId) })]));

        if (room is not null)
            outgoing.Add(new LifecycleNotice(HubRoomNotifier.ThreadDeleted, room.Id, m.ThreadId, [.. room.People]));
        outgoing.Add(new SweepDeletedThread(m.ThreadId, erased.TurnIds).DelayedFor(SweepDelay));
        // Task 11: when the room is Gone, publish DeleteRoom(room.Id) here; nothing sets Gone until then.
        return outgoing;
    }
}
