using Marten;
using Meshstead.Artifacts;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// Delete again what a tool call still running at the erase may have written after it: its run and reply, a spilled result,
/// a shared file's bytes and record, its checkpoint record, its network use, and the checkpoints' files in the sandbox. Sent
/// <see cref="DeleteThreadHandler.SweepDelay"/> after the erase. <see cref="Checkpoints"/> are the ones the erase asked the
/// sandbox to delete (trailing and optional: a sweep sent without it asks again only for records found now).
/// </summary>
[MessageIdentity("meshstead.thread.sweep-deleted.v1")]
public sealed record SweepDeletedThread(Guid ThreadId, List<Guid> TurnIds, List<CheckpointFile>? Checkpoints = null);

public static class SweepDeletedThreadHandler
{
    public static void Configure(HandlerChain chain) => DeleteThreadHandler.Configure(chain);

    /// <summary>
    /// In the catch around <see cref="Handle"/> and the commit and outbox flush that follow it: a failure is reported as the erase's are
    /// (<see cref="DeleteThreadHandler.OnException"/>). It must throw, for the same reasons: returning would swallow it and send the failed commit's messages.
    /// </summary>
    public static void OnException(Exception e, SweepDeletedThread m, Envelope envelope, ILogger<SweepDeletedThread> log) =>
        throw DeleteThreadHandler.Failed("Sweeping", m.ThreadId, envelope, log, e);

    /// <summary>
    /// Each delete is a no-op when there is nothing there, so a sweep run twice is fine. The checkpoints' files are asked for
    /// again (the erase's, and any record written since), returned so that Wolverine sends them with the one commit it makes
    /// after this returns.
    /// </summary>
    public static async Task<OutgoingMessages> Handle(SweepDeletedThread m, IDocumentSession session, IArtifactFileStore files,
        CheckpointStore checkpoints, CancellationToken ct)
    {
        await files.DeleteThreadAsync(m.ThreadId);
        var late = await checkpoints.FilesOfThreadAsync(m.ThreadId, ct);
        var lateBaselines = await checkpoints.BaselineTurnIdsOfThreadAsync(m.ThreadId, ct);
        ThreadEraser.DeleteTurnKeyed(session, m.TurnIds);
        session.DeleteWhere<ChatArtifact>(a => a.ThreadId == m.ThreadId);
        session.DeleteWhere<WorkspaceCheckpoint>(c => c.ThreadId == m.ThreadId);
        foreach (var turn in lateBaselines) session.Delete<TurnBaseline>(turn);
        session.DeleteWhere<NetworkUse>(n => n.ThreadId == m.ThreadId);
        return [.. DeleteThreadHandler.RemoveFiles([.. m.Checkpoints ?? [], .. late])];
    }
}
