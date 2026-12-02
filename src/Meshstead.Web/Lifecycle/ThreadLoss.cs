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

public static class ThreadLossEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue with the chat and its own room for someone in the
    /// chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// What deleting this chat would lose, for the caller: the files shared in it that they may see, and, only with
    /// <c>workspace=true</c> and only in a private room (the one place a chat's delete can clear the workspace), the workspace's size when
    /// they may read it. A 404 problem (from <see cref="LoadAsync"/>) unless the caller is in the chat's room now.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/loss")]
    public static async Task<LossView> Get([NotBody] ConversationThread thread, [NotBody] Room room, [NotBody] Person caller, IQuerySession session,
        ChatArtifactStore artifacts, IOrgSnapshotSource snapshots, ISandboxClient sandbox, BackupSettings backup, ILogger logger, CancellationToken ct,
        bool workspace = false)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var asked = LossCounts.ChatWorkspacesOf(room, workspace);
        return await LossCounts.ReadAsync([thread], asked, new PersonId(caller.Id), org, session, artifacts, sandbox, backup, logger, ct);
    }
}
