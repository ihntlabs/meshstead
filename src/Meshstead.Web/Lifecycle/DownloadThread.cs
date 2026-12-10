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

public static class DownloadThreadEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue with the chat and its own room for someone in the
    /// chat's room, otherwise a 404 problem with the fixed RFC body, so a refusal never starts the zip. The caller is the caller
    /// middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// This chat's shared files the caller may see, as a zip (<c>chat.zip</c>), streamed and never stored; with <c>workspace=true</c>, in a
    /// private room, also the workspace's zip when the caller may read it (<see cref="DownloadZip"/>). A chat of a shared room never
    /// takes the room's workspace with it, so it holds none there. A 404 problem (from <see cref="LoadAsync"/>) unless the caller is in
    /// the chat's room now.
    /// </summary>
    // Idiom deviation: the answer is a zip streamed straight to the response (DownloadZip.Result writes it, never stored), not a
    // resource Wolverine can serialize, so this stays IResult (skill wolverine-http-return-types, decision table last row: "a
    // redirect, file/stream/zip"). Its refusal is no longer here: the gate is LoadAsync's, a ProblemDetails.
    [WolverineGet("/api/threads/{threadId}/download")]
    public static async Task<IResult> Get([NotBody] ConversationThread thread, [NotBody] Room room, [NotBody] Person caller, IQuerySession session,
        ChatArtifactStore artifacts, IConversationReader reader, IOrgSnapshotSource snapshots, ISandboxClient sandbox, IArtifactFileStore files, TimeProvider clock, ILogger logger,
        CancellationToken ct, bool workspace = false)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var asked = LossCounts.ChatWorkspacesOf(room, workspace);
        var plan = await DownloadZip.PlanAsync([thread], null, asked, new PersonId(caller.Id), org, session, artifacts, reader, room, logger, ct);
        return new DownloadZip.Result(plan, "chat.zip", sandbox, files, clock, logger);
    }
}
