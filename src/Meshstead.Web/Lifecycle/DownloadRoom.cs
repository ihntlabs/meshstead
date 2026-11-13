using System.Security.Claims;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class DownloadRoomEndpoint
{
    /// <summary>
    /// The room as a zip (<c>room.zip</c>), streamed and never stored: each chat's shared files the caller may see, the room's lists they may
    /// read, and, unless <c>workspace=false</c>, the room's workspace when they may read it (<see cref="DownloadZip"/>). 404 unless the caller
    /// is in the room now: an admin who manages a room without being in it can't read it this way either.
    /// </summary>
    [WolverineGet("/api/rooms/{roomId}/download")]
    public static async Task<IResult> Get(Guid roomId, ClaimsPrincipal user, IQuerySession session, ChatArtifactStore artifacts,
        IOrgSnapshotSource snapshots, ISandboxClient sandbox, IArtifactFileStore files, TimeProvider clock, ILogger logger, CancellationToken ct,
        bool workspace = true)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberRoomAsync(roomId, caller, ct) is not { } room) return Results.NotFound();

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var chats = await LossCounts.ChatsOfAsync(session, room.Id, ct);
        var plan = await DownloadZip.PlanAsync(chats, new RoomId(room.Id), workspace ? LossCounts.WorkspaceOf(room) : null,
            new PersonId(caller.Id), org, session, artifacts, logger, ct);
        return new DownloadZip.Result(plan, "room.zip", sandbox, files, clock, logger);
    }
}
