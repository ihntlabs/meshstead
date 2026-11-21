using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

/// <summary>
/// What the panel's read endpoints share: the opaque reference is a turn id, and the endpoint turns it back into the one
/// checkpoint it may name before any sandbox file operation is made. Who may read is judged twice, both against the org as it
/// is now: <see cref="CheckpointAuthority.CanSee"/> (the recorded scope) and <see cref="Workspaces.ViewerMayReadAsync"/> (the
/// taint the workspace holds now). Every refusal is the same fixed 404 problem, so a reference names nothing to whoever may
/// not read it, and a refused request never reaches the sandbox.
/// </summary>
public static class WorkspacePanelAccess
{
    /// <summary>The folder the caller asked for, normalized, and the sandbox's listing of it, loaded together once the gates pass.</summary>
    public sealed record PanelFolder(string Path, FileListing Listing);

    /// <summary>
    /// The checkpoint <paramref name="reference"/> names in <paramref name="thread"/>'s panel, when <paramref name="caller"/>
    /// may read that workspace now. The reference must parse as a bare turn id (what <see cref="ThreadWorkspaceView.Ref"/>
    /// carries), the store's record must be of this thread with a current <see cref="CheckpointAuthority.CanSee"/>, the
    /// recorded scope must read and name a person or a room (anything else fails closed), and
    /// <see cref="Workspaces.ViewerMayReadAsync"/> must agree against the workspace's taint as it is now. The workspace key
    /// never leaves this check: the endpoints take the checkpoint record, not the key.
    /// </summary>
    public static async Task<(ProblemDetails Refusal, WorkspaceCheckpoint? Checkpoint)> CheckAsync(ConversationThread thread, string reference,
        Person caller, IQuerySession session, CheckpointStore checkpoints, IOrgSnapshotSource snapshots, ILogger logger, CancellationToken ct)
    {
        if (!Guid.TryParseExact(reference, "N", out var turnId)) return (Refusals.NotFound(), null);
        var checkpoint = await checkpoints.VisibleWorkspaceAsync(thread.Id, turnId, new PersonId(caller.Id), ct);
        if (checkpoint is null) return (Refusals.NotFound(), null);
        if (!Scope.TryParse(checkpoint.Scope, out var scope) || scope.Kind is not (ScopeKind.Person or ScopeKind.Room))
            return (Refusals.NotFound(), null);
        var org = await snapshots.GetAsync(new OrgId(thread.OrgId), ct);
        return await Workspaces.ViewerMayReadAsync(new Workspace(checkpoint.Workspace, scope), new PersonId(caller.Id), org, session, ct, logger)
            ? (WolverineContinue.NoProblems, checkpoint)
            : (Refusals.NotFound(), null);
    }

    /// <summary>503 with the sandbox's own safe message: the folder or file cannot be read while the sandbox cannot be reached.</summary>
    public static ProblemDetails Unavailable(SandboxUnavailableException e) =>
        new() { Status = StatusCodes.Status503ServiceUnavailable, Title = e.Message };
}
