using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record StartThread(string? Title);
public sealed record ThreadCreated(Guid ThreadId);

public static class StartThreadEndpoint
{
    [WolverinePost("/api/rooms/{roomId}/threads")]
    public static async Task<IResult> Post(Guid roomId, StartThread cmd, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var room = await session.MemberRoomAsync(roomId, caller, ct);
        if (room is null) return Results.NotFound();
        if (room.Archived) return Results.Problem(statusCode: 409, title: SetRoomPeopleEndpoint.ArchivedTitle);

        var title = string.IsNullOrWhiteSpace(cmd.Title) ? "New conversation" : cmd.Title.Trim();
        if (title.Length > Messages.MaxTitleLength)
            return Results.Problem(statusCode: 400, title: "A thread title is at most 200 characters.");

        var threadId = Guid.NewGuid();
        session.Events.StartStream<ConversationThread>(threadId, new ThreadStarted(threadId, room.Id, room.OrgId, title, caller.Id));
        return Results.Created($"/api/threads/{threadId}", new ThreadCreated(threadId));
    }
}
