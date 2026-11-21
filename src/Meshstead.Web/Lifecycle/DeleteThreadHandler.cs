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
    /// In the catch around <see cref="Handle"/> and the commit and outbox flush that follow it: whatever fails (the files, the
    /// erase, the commit, a cancellation) is logged as the thread's id, the attempt and the exception's type, and rethrown as
    /// <see cref="ThreadEraseFailedException"/>, because the underlying message can hold a file path or a statement's text.
    /// It must throw: an <c>OnException</c> that returns normally swallows the failure, the message is acknowledged with the
    /// chat half-erased and nothing left to retry it, and the messages of the commit that failed are sent all the same
    /// (Wolverine clears them only for a failure it sees). What it throws (ids and a type) is what the retry policy in
    /// <see cref="Configure"/> sees and stores.
    /// </summary>
    public static void OnException(Exception e, DeleteThread m, Envelope envelope, ILogger<DeleteThread> log) =>
        throw Failed("Erasing", m.ThreadId, envelope, log, e);

    /// <summary>
    /// Each step is safe to repeat. No record, or one already complete: nothing to do. Then the chat's files on the core's
    /// disk, while the database still says whose they are; then, staged for the one commit Wolverine makes after this returns,
    /// the erase (<see cref="ThreadEraser"/>), the record's <see cref="ThreadDeletion.CompletedAt"/>, a
    /// <see cref="RemoveCheckpointFiles"/> per workspace for the checkpoints' files (and each one's "before undo" copy), and,
    /// when the workspace was to go too, its taint, all its checkpoint records and <see cref="RemoveWorkspace"/> (sent again
    /// with the sweep, for an empty workspace a racing usage call may have made). The room's people are told
    /// (<see cref="LifecycleNotice.ThreadDeleted"/>: its people only, not an owner outside them), and the sweep is scheduled.
    /// The messages are returned, so Wolverine puts them in the outbox before that commit: a commit that fails sends none of
    /// them, leaves the record incomplete, and the next delivery starts again from the files. Failures are redacted by
    /// <see cref="OnException"/>.
    /// <para>
    /// No <c>SettleCheckpoint</c> is sent for the turns the close failed: settling measures a checkpoint's files for its undo
    /// card, and both the card's record and the files are deleted here.
    /// </para>
    /// </summary>
    public static async Task<OutgoingMessages> Handle(DeleteThread m, IDocumentSession session, IArtifactFileStore files, ThreadEraser eraser,
        CheckpointStore checkpoints, TimeProvider clock, ILogger<DeleteThread> log, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var threadId = m.ThreadId;
        var deletion = await session.LoadAsync<ThreadDeletion>(threadId, ct);
        if (deletion is null or { CompletedAt: not null }) return messages;

        await files.DeleteThreadAsync(threadId);
        var erased = await eraser.EraseAsync(session, threadId, ct);
        var room = await session.LoadAsync<Room>(deletion.RoomId, ct);

        // The whole record, in the session that loaded it above: a re-send (DeleteThreadEndpoint) writes only ResentAt.
        deletion.CompletedAt = clock.GetUtcNow();
        session.Store(deletion);

        string? cleared = null;
        if (deletion.ClearedWorkspace)
        {
            // Never block the database erase on the workspace: a room that can't name it leaves the workspace, and says so.
            if (room is null)
                log.LogWarning("Deleted thread {ThreadId} asked for its workspace to be cleared, but room {RoomId} is gone; the workspace is left",
                    threadId, deletion.RoomId);
            else if (room.Kind != RoomKind.Private
                     || Workspaces.TryOfRoom(room.Id, shared: false, room.People, room.Agents) is not { } workspace)
                log.LogWarning("Deleted thread {ThreadId} asked for its workspace to be cleared, but room {RoomId} does not name one; the workspace is left",
                    threadId, room.Id);
            else
            {
                cleared = workspace.Key;
                session.Delete<WorkspaceTaint>(cleared);
                // The workspace goes whole: its checkpoints (other chats' too), their baselines with them, in this unit of work.
                var workspaceBaselines = await checkpoints.BaselineTurnIdsOfWorkspaceAsync(cleared, ct);
                session.DeleteWhere<WorkspaceCheckpoint>(c => c.Workspace == cleared);
                foreach (var turn in workspaceBaselines) session.Delete<TurnBaseline>(turn);
                messages.Add(new RemoveWorkspace(cleared));
                messages.Add(new RemoveWorkspace(cleared).DelayedFor(SweepDelay));
            }
        }
        // A workspace that goes whole takes its checkpoints with it.
        var keptFiles = erased.Checkpoints.Where(c => c.Workspace != cleared).ToList();
        messages.AddRange(RemoveFiles(keptFiles));

        if (room is not null) messages.Add(LifecycleNotice.ThreadDeleted(room, threadId));
        messages.Add(new SweepDeletedThread(threadId, erased.TurnIds, [.. erased.Checkpoints]).DelayedFor(SweepDelay));
        // A room being deleted erases its chats one at a time: this one's erase is what tells it to take the next.
        if (room is { Gone: true }) messages.Add(new DeleteRoom(room.Id));
        return messages;
    }

    /// <summary>One <see cref="RemoveCheckpointFiles"/> per workspace: each checkpoint and its "before undo" copy.</summary>
    public static IEnumerable<RemoveCheckpointFiles> RemoveFiles(IEnumerable<CheckpointFile> checkpoints) =>
        checkpoints.GroupBy(c => c.Workspace).Select(w => new RemoveCheckpointFiles(w.Key,
            [.. w.SelectMany(c => new[] { c.CheckpointId, CheckpointId.BeforeUndoOf(c.CheckpointId) }).Distinct()]));

    /// <summary>Logs a failed erase or sweep as ids, the attempt and the exception's type only, and gives the exception to throw.</summary>
    public static ThreadEraseFailedException Failed(string what, Guid threadId, Envelope envelope, ILogger log, Exception e)
    {
        log.LogWarning("{What} deleted thread {ThreadId} failed on attempt {Attempt}: {ExceptionType}",
            what, threadId, envelope.Attempts, e.GetType().FullName);
        return new ThreadEraseFailedException(threadId);
    }
}
