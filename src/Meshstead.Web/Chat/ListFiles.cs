using System.Security.Claims;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListFilesEndpoint
{
    /// <summary>
    /// The thread's shared files the caller may see, oldest first, each exactly as the hub's <c>turnPart</c> draws it. 404
    /// unless the caller is in the thread's room now.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/files")]
    public static async Task<IReadOnlyList<TurnPartView>?> Get(Guid threadId, ClaimsPrincipal user, IQuerySession session,
        ChatArtifactStore artifacts, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return null;

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var listed = await artifacts.ListForViewerAsync(threadId, new PersonId(caller.Id), org, ct);
        return [.. listed.Select(TurnPartView.From)];
    }
}
