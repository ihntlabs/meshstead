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

public static class DownloadRoomEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberAsync"/>): a continue for someone in the room, otherwise a 404 problem with the
    /// fixed RFC body, so a refusal never starts the zip. An admin who manages a room without being in it can't read it this way either.
    /// The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, caller, ct);

    /// <summary>
    /// The room as a zip (<c>room.zip</c>), streamed and never stored: each chat's shared files the caller may see, the room's lists they may
    /// read, and, unless <c>workspace=false</c>, the room's workspace when they may read it (<see cref="DownloadZip"/>). A 404 problem
    /// (from <see cref="LoadAsync"/>) unless the caller is in the room now.
    /// </summary>
    // Idiom deviation: the answer is a zip streamed straight to the response (DownloadZip.Result writes it, never stored), not a
    // resource Wolverine can serialize, so this stays IResult (skill wolverine-http-return-types, decision table last row: "a
    // redirect, file/stream/zip"). Its refusal is no longer here: the gate is LoadAsync's, a ProblemDetails.
    [WolverineGet("/api/rooms/{roomId}/download")]
    public static async Task<IResult> Get([NotBody] Room room, [NotBody] Person caller, IQuerySession session, ChatArtifactStore artifacts,
        IConversationReader reader, IOrgSnapshotSource snapshots, ISandboxClient sandbox, IArtifactFileStore files, TimeProvider clock, ILogger logger, CancellationToken ct,
        bool workspace = true)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var chats = await LossCounts.ChatsOfAsync(session, room.Id, ct);
        var plan = await DownloadZip.PlanAsync(chats, new RoomId(room.Id), workspace ? LossCounts.WorkspacesOf(room) : null,
            new PersonId(caller.Id), org, session, artifacts, reader, room, logger, ct);
        return new DownloadZip.Result(plan, "room.zip", sandbox, files, clock, logger);
    }
}
