using Marten;
using Meshstead.Artifacts;
using Meshstead.Tools;
using Wolverine.Attributes;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// Delete again what a tool call still running at the erase may have written after it: its run and reply, a spilled result,
/// a shared file's bytes and record, its checkpoint record. Sent <see cref="DeleteThreadHandler.SweepDelay"/> after the erase.
/// </summary>
[MessageIdentity("meshstead.thread.sweep-deleted.v1")]
public sealed record SweepDeletedThread(Guid ThreadId, List<Guid> TurnIds);

public static class SweepDeletedThreadHandler
{
    public static void Configure(Wolverine.Runtime.Handlers.HandlerChain chain) => DeleteThreadHandler.Configure(chain);

    /// <summary>Each delete is a no-op when there is nothing there, so a sweep run twice is fine.</summary>
    public static async Task Handle(SweepDeletedThread m, IDocumentSession session, IArtifactFileStore files)
    {
        await files.DeleteThreadAsync(m.ThreadId);
        ThreadEraser.DeleteTurnKeyed(session, m.TurnIds);
        session.DeleteWhere<ChatArtifact>(a => a.ThreadId == m.ThreadId);
        session.DeleteWhere<WorkspaceCheckpoint>(c => c.ThreadId == m.ThreadId);
    }
}
