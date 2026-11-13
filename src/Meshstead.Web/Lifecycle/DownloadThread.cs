using System.Security.Claims;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class DownloadThreadEndpoint
{
    /// <summary>
    /// This chat's shared files the caller may see, as a zip (<c>chat.zip</c>), streamed and never stored; with <c>workspace=true</c>, in a
    /// private room, also the workspace's zip when the caller may read it (<see cref="DownloadZip"/>). A chat of a shared room never
    /// takes the room's workspace with it, so it holds none there. 404 unless the caller is in the chat's room now.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/download")]
    public static async Task<IResult> Get(Guid threadId, ClaimsPrincipal user, IQuerySession session, ChatArtifactStore artifacts,
        IOrgSnapshotSource snapshots, ISandboxClient sandbox, IArtifactFileStore files, TimeProvider clock, ILogger logger, CancellationToken ct,
        bool workspace = false)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is not var (thread, room)) return Results.NotFound();

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var asked = workspace && room.Kind == RoomKind.Private ? LossCounts.WorkspaceOf(room) : null;
        var plan = await DownloadZip.PlanAsync([thread], null, asked, new PersonId(caller.Id), org, session, artifacts, logger, ct);
        return new DownloadZip.Result(plan, "chat.zip", sandbox, files, clock, logger);
    }
}
