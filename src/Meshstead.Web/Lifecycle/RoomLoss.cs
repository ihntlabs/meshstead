using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class RoomLossEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberAsync"/>): a continue for someone in the room, otherwise a 404 problem with the
    /// fixed RFC body. An admin who manages a room without being in it is not told what is in it. The caller is the caller
    /// middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, caller, ct);

    /// <summary>
    /// What deleting this room would lose, for the caller: its open chats, the files shared in them that the caller may see, and the room's
    /// workspace when they may read it. A 404 problem (from <see cref="LoadAsync"/>) unless the caller is in the room now.
    /// </summary>
    [WolverineGet("/api/rooms/{roomId}/loss")]
    public static async Task<LossView> Get([NotBody] Room room, [NotBody] Person caller, IQuerySession session, ChatArtifactStore artifacts,
        IOrgSnapshotSource snapshots, ISandboxClient sandbox, BackupSettings backup, ILogger logger, CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var chats = await LossCounts.ChatsOfAsync(session, room.Id, ct);
        return await LossCounts.ReadAsync(chats, LossCounts.WorkspacesOf(room), new PersonId(caller.Id), org, session, artifacts, sandbox, backup, logger, ct);
    }
}
