using Marten;
using Meshstead.Artifacts;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// Delete again what a tool call still running at the erase may have written after it: its run and reply, a spilled result,
/// a shared file's bytes and record, its checkpoint record, and the checkpoints' files in the sandbox. Sent
/// <see cref="DeleteThreadHandler.SweepDelay"/> after the erase. <see cref="Checkpoints"/> are the ones the erase asked the
/// sandbox to delete (trailing and optional: a sweep sent without it asks again only for records found now).
/// </summary>
[MessageIdentity("meshstead.thread.sweep-deleted.v1")]
public sealed record SweepDeletedThread(Guid ThreadId, List<Guid> TurnIds, List<CheckpointFile>? Checkpoints = null);

public static class SweepDeletedThreadHandler
{
    public static void Configure(HandlerChain chain) => DeleteThreadHandler.Configure(chain);

    /// <summary>
    /// Each delete is a no-op when there is nothing there, so a sweep run twice is fine. The checkpoints' files are asked for
    /// again (the erase's, and any record written since), in the same commit; failures are reported as the erase's are.
    /// </summary>
    public static async Task Handle(SweepDeletedThread m, IDocumentSession session, IArtifactFileStore files, CheckpointStore checkpoints,
        IMessageBus bus, Envelope envelope, ILogger<SweepDeletedThread> log, CancellationToken ct)
    {
        try
        {
            await files.DeleteThreadAsync(m.ThreadId);
            var late = await checkpoints.FilesOfThreadAsync(m.ThreadId, ct);
            ThreadEraser.DeleteTurnKeyed(session, m.TurnIds);
            session.DeleteWhere<ChatArtifact>(a => a.ThreadId == m.ThreadId);
            session.DeleteWhere<WorkspaceCheckpoint>(c => c.ThreadId == m.ThreadId);
            foreach (var remove in DeleteThreadHandler.RemoveFiles([.. m.Checkpoints ?? [], .. late])) await bus.PublishAsync(remove);
            // Commit inside the try, so a failure is logged redacted.
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e)
        {
            throw DeleteThreadHandler.Failed("Sweeping", m.ThreadId, envelope, log, e);
        }
    }
}
