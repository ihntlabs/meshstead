using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListCheckpointsEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat for someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller
    /// middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// The thread's checkpoints that the caller may see, newest first, at most ten, each with what the caller may do with
    /// it and what an undo would take with it. A person's own workspace is listed only to that person. A 404 problem (from
    /// <see cref="LoadAsync"/>) unless the caller is in the thread's room.
    /// <para>
    /// A checkpoint's change details (the filenames and the count) are filled only when the caller may read the workspace
    /// <em>as it is now</em> - the recorded scope put them on the list, but the taint read decides what they are shown of its
    /// files. A failure hides the details alone: the generic card and the undo affordance stay exactly as they were.
    /// </para>
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/checkpoints")]
    public static async Task<IReadOnlyList<CheckpointView>> Get(Guid threadId, [NotBody] ConversationThread thread, [NotBody] Person caller,
        IQuerySession session, CheckpointStore checkpoints, IOrgSnapshotSource snapshots, ILoggerFactory logs, CancellationToken ct, string? group = null)
    {
        var listed = await checkpoints.ListForThreadAsync(threadId, new PersonId(caller.Id), ct, group);
        if (listed.Count == 0) return [];
        var names = await CheckpointAnswers.NamesAsync(session, thread.OrgId, ct);
        var org = await snapshots.GetAsync(new OrgId(thread.OrgId), ct);
        var viewer = new PersonId(caller.Id);
        var views = new List<CheckpointView>(listed.Count);
        foreach (var info in listed)
        {
            if (info.Checkpoint.TurnChanges is { } rawDiff
                && info.Checkpoint.UndoneAt is null
                && ManifestDiff.FilterDotPaths(rawDiff).Total == 0)
            {
                continue;
            }
            var includeDetails = Scope.TryParse(info.Checkpoint.Scope, out var scope)
                && Workspaces.ViewerMayRead(new Workspace(info.Checkpoint.Workspace, scope), viewer, org);
            views.Add(CheckpointView.For(info, names, includeDetails));
        }
        return views;
    }
}
