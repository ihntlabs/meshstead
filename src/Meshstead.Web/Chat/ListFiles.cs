using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListFilesEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue for
    /// someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// The thread's shared files the caller may see, oldest first, each exactly as the hub's <c>turnPart</c> draws it. A 404
    /// problem (from <see cref="LoadAsync"/>) unless the caller is in the thread's room now.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/files")]
    public static async Task<IReadOnlyList<TurnPartView>> Get(Guid threadId, [NotBody] Person caller, ChatArtifactStore artifacts,
        IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var listed = await artifacts.ListForViewerAsync(threadId, new PersonId(caller.Id), org, ct);
        return [.. listed.Select(TurnPartView.From)];
    }
}
