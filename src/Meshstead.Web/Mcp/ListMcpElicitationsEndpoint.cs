using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Mcp;

public sealed record McpElicitationListScene(IReadOnlyList<McpElicitationView> Items);

public static class ListMcpElicitationsEndpoint
{
    public static async Task<(ProblemDetails, McpElicitationListScene?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        IMcpElicitationCoordinator coordinator,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (thread is null || room is null)
            return (problem, null);

        var org = await snapshots.GetAsync(new OrgId(thread.OrgId), ct);
        var names = await AuthorNames.LoadAsync(session, thread.OrgId, ct);
        var pending = coordinator.ListForThread(threadId);

        var viewer = new PersonId(caller.Id);
        var roomId = new RoomId(room.Id);
        var items = new List<McpElicitationView>();
        foreach (var req in pending)
        {
            if (!ApprovalAuthority.CanSeeElicitation(viewer, req, roomId, org))
                continue;
            var (canAccept, canDecline) = ApprovalAuthority.ForElicitation(viewer, req, roomId, org);
            items.Add(McpElicitationView.Of(req, names.Person(req.TargetPersonId), canAccept, canDecline));
        }

        return (WolverineContinue.NoProblems, new McpElicitationListScene(items));
    }

    [WolverineGet("/api/threads/{threadId}/mcp-elicitations")]
    public static IReadOnlyList<McpElicitationView> Get(
        [NotBody] Person caller,
        [NotBody] McpElicitationListScene scene) => scene.Items;
}
