using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListWorkspaceFilesEndpoint
{
    /// <summary>
    /// The read, in the order its checks run: the member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>), then the
    /// reference and who may read it (<see cref="WorkspacePanelAccess.CheckAsync"/>), then the path
    /// (<see cref="SandboxPath.TryNormalize"/>; a bad path is the fixed 400 with the path's own title), and only then the
    /// sandbox's listing. A folder the sandbox does not hold, like every gate's refusal, is the fixed 404 problem; the
    /// sandbox's own wrong-kind
    /// 400 (a file asked as a folder, a folder asked as a file, an unreadable file) is the request's badness, answered with the
    /// sandbox's fixed title; and a sandbox that cannot be reached is a 503 with its own safe message. The endpoint method
    /// runs only for a listing the caller may see; the workspace key never leaves this loader.
    /// </summary>
    public static async Task<(ProblemDetails, WorkspaceCheckpoint?, WorkspacePanelAccess.PanelFolder?)> LoadAsync(Guid threadId, string reference,
        string? path, [NotBody] Person caller, IQuerySession session, CheckpointStore checkpoints, IOrgSnapshotSource snapshots,
        ISandboxClient sandbox, ILoggerFactory logs, CancellationToken ct)
    {
        var (gate, thread, _) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems)) return (gate, null, null);
        var (refusal, checkpoint) = await WorkspacePanelAccess.CheckAsync(thread!, reference, caller, session, checkpoints, snapshots,
            logs.CreateLogger("Meshstead.Web.Chat.WorkspacePanel"), ct);
        if (!ReferenceEquals(refusal, WolverineContinue.NoProblems)) return (refusal, null, null);
        if (!SandboxPath.TryNormalize(path, out var folder, out var error)) return (Refusals.BadRequest(error), null, null);
        FileListing? listing;
        try
        {
            using (WorkspaceExecutionContext.PushViewer(caller.Id))
            {
                listing = await sandbox.ListAsync(checkpoint!.Workspace, folder, ct);
            }
        }
        catch (SandboxBadRequestException e)
        {
            return (Refusals.BadRequest(e.Title), null, null);
        }
        catch (SandboxUnavailableException e)
        {
            return (WorkspacePanelAccess.Unavailable(e), null, null);
        }
        return listing is null ? (Refusals.NotFound(), null, null) : (WolverineContinue.NoProblems, checkpoint, new WorkspacePanelAccess.PanelFolder(folder, listing));
    }

    /// <summary>
    /// One folder of the workspace the reference names, behind <see cref="LoadAsync"/>. Each entry carries whether the
    /// thread's latest <em>measured</em> turn of this workspace changed it (or, for a folder, anything under it): an earlier
    /// turn's changes are not marked once a later turn was measured, and an unmeasured turn marks nothing.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/workspaces/{reference}/files")]
    public static async Task<WorkspaceFolderView> Get(Guid threadId, [NotBody] WorkspaceCheckpoint checkpoint,
        [NotBody] WorkspacePanelAccess.PanelFolder folder, CheckpointStore checkpoints, CancellationToken ct)
    {
        var latest = await checkpoints.LatestMeasuredChangesAsync(threadId, checkpoint.Workspace, ct);
        return WorkspaceFolderView.For(folder, latest);
    }
}
