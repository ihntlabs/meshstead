using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ReadWorkspaceFileEndpoint
{
    /// <summary>
    /// The read, in the order its checks run: the member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>), then the
    /// reference and who may read it (<see cref="WorkspacePanelAccess.CheckAsync"/>), then the path
    /// (<see cref="SandboxPath.TryNormalize"/>; a bad path is the fixed 400 with the path's own title, and the workspace's top
    /// folder is not a file), and only then the file. A path the sandbox does not hold, like every gate's refusal, is the fixed
    /// 404 problem; the sandbox's own wrong-kind 400 (a folder asked as a file, an unreadable file) is the request's badness,
    /// answered with the sandbox's fixed title; and a sandbox that cannot be reached is a 503 with its own safe message. The
    /// endpoint method runs only for a file the caller may see; the workspace key never leaves this loader. The path is read by
    /// the sandbox exactly as the agent's own tools read it: the sandbox's file and parent-symlink behavior applies, and this
    /// endpoint claims no no-follow guarantee of its own.
    /// </summary>
    public static async Task<(ProblemDetails, FileContent?)> LoadAsync(Guid threadId, string reference, string? path, [NotBody] Person caller,
        IQuerySession session, CheckpointStore checkpoints, IOrgSnapshotSource snapshots, ISandboxClient sandbox, ILoggerFactory logs,
        CancellationToken ct)
    {
        var (gate, thread, _) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems)) return (gate, null);
        var (refusal, checkpoint) = await WorkspacePanelAccess.CheckAsync(thread!, reference, caller, session, checkpoints, snapshots,
            logs.CreateLogger("Meshstead.Web.Chat.WorkspacePanel"), ct);
        if (!ReferenceEquals(refusal, WolverineContinue.NoProblems)) return (refusal, null);
        if (!SandboxPath.TryNormalize(path, out var file, out var error)) return (Refusals.BadRequest(error), null);
        if (file == ".") return (Refusals.BadRequest(ExportProblems.NotAFile), null);
        FileContent? content;
        try
        {
            using (WorkspaceExecutionContext.PushViewer(caller.Id))
            {
                content = await sandbox.ReadFileAsync(checkpoint!.Workspace, file, ct);
            }
        }
        catch (SandboxBadRequestException e)
        {
            return (Refusals.BadRequest(e.Title), null);
        }
        catch (SandboxUnavailableException e)
        {
            return (WorkspacePanelAccess.Unavailable(e), null);
        }
        return content is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, content);
    }

    /// <summary>
    /// One file of the workspace the reference names, behind <see cref="LoadAsync"/>: its text, its size, whether the sandbox
    /// cut it, whether it is binary. A binary file carries no bytes - the text is empty and the size and flag describe it, as
    /// the sandbox's own read route answers it.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/workspaces/{reference}/file")]
    public static FileContent Get([NotBody] FileContent file) => file with { Text = file.Binary ? "" : file.Text };
}
