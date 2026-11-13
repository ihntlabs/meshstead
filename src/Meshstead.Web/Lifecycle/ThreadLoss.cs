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

public static class ThreadLossEndpoint
{
    /// <summary>
    /// What deleting this chat would lose, for the caller: the files shared in it that they may see, and, only with
    /// <c>workspace=true</c> and only in a private room (the one place a chat's delete can clear the workspace), the workspace's size when
    /// they may read it. 404 unless the caller is in the chat's room now.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/loss")]
    public static async Task<LossView?> Get(Guid threadId, ClaimsPrincipal user, IQuerySession session, ChatArtifactStore artifacts,
        IOrgSnapshotSource snapshots, ISandboxClient sandbox, BackupSettings backup, ILogger logger, CancellationToken ct, bool workspace = false)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is not var (thread, room)) return null;

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var asked = workspace && room.Kind == RoomKind.Private ? LossCounts.WorkspaceOf(room) : null;
        return await LossCounts.ReadAsync([thread], asked, new PersonId(caller.Id), org, session, artifacts, sandbox, backup, logger, ct);
    }
}
