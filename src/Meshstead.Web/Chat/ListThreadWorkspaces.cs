using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListThreadWorkspacesEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat for someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// The workspaces this chat's turns touched that the caller may see, newest last change first, each as an opaque reference
    /// (the latest turn's id - never a workspace key), a label (the person for a person's workspace, the room for the room's),
    /// the agent, and when the workspace was last changed. A turn that only read the files is not here: it kept no record.
    /// A 404 problem (from <see cref="LoadAsync"/>) unless the caller is in the thread's room; the room the gate loaded is the
    /// one the labels read, no second read.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/workspaces")]
    public static async Task<IReadOnlyList<ThreadWorkspaceView>> Get(Guid threadId, [NotBody] ConversationThread thread, [NotBody] Room room,
        [NotBody] Person caller, IQuerySession session, CheckpointStore checkpoints, CancellationToken ct)
    {
        var visible = await checkpoints.VisibleThreadWorkspacesAsync(threadId, new PersonId(caller.Id), ct);
        if (visible.Count == 0) return [];
        var names = await CheckpointAnswers.NamesAsync(session, thread.OrgId, ct);
        return [.. visible.Select(c => ViewOf(c, room, names))];
    }

    private static ThreadWorkspaceView ViewOf(WorkspaceCheckpoint checkpoint, Room? room, IReadOnlyDictionary<Guid, string> names) =>
        new(checkpoint.TurnId.ToString("N"), LabelOf(checkpoint, room, names), checkpoint.Agent, checkpoint.LastChangedAt, WorkspaceGroup.Of(checkpoint.Workspace));

    private static string LabelOf(WorkspaceCheckpoint checkpoint, Room? room, IReadOnlyDictionary<Guid, string> names) =>
        Scope.TryParse(checkpoint.Scope, out var scope) && scope.Kind == ScopeKind.Person
            ? CheckpointAnswers.NameOf(checkpoint.Speaker, names)
            : room?.Name ?? "Workspace";
}
