using System.Security.Claims;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class RoomLossEndpoint
{
    /// <summary>
    /// What deleting this room would lose, for the caller: its open chats, the files shared in them that the caller may see, and the room's
    /// workspace when they may read it. 404 unless the caller is in the room now: an admin who manages a room without being in it is not
    /// told what is in it.
    /// </summary>
    [WolverineGet("/api/rooms/{roomId}/loss")]
    public static async Task<LossView?> Get(Guid roomId, ClaimsPrincipal user, IQuerySession session, ChatArtifactStore artifacts,
        IOrgSnapshotSource snapshots, ISandboxClient sandbox, BackupSettings backup, ILogger logger, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberRoomAsync(roomId, caller, ct) is not { } room) return null;

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var chats = await LossCounts.ChatsOfAsync(session, room.Id, ct);
        return await LossCounts.ReadAsync(chats, LossCounts.WorkspaceOf(room), new PersonId(caller.Id), org, session, artifacts, sandbox, backup, logger, ct);
    }
}
