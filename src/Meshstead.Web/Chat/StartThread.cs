using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Chat;

public sealed record StartThread(string? Title);
public sealed record ThreadCreated(Guid ThreadId);

public static class StartThreadEndpoint
{
    public const string DefaultTitle = "New conversation";
    public const string TitleLengthTitle = "A thread title is at most 200 characters.";

    /// <summary>The member gate (<see cref="RoomAccess.MemberAsync"/>): a continue for someone in the room, otherwise an empty 404.</summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, user, ct);

    /// <summary>After the gate, in this order: 409 for an archived room (restore it first); 400 for a title over <see cref="Messages.MaxTitleLength"/> once trimmed.</summary>
    public static IResult Validate(StartThread cmd, [NotBody] Room room)
    {
        if (room.Archived) return RoomAccess.ArchivedRefusal();
        if (TitleOf(cmd).Length > Messages.MaxTitleLength) return Results.Problem(statusCode: 400, title: TitleLengthTitle);
        return WolverineContinue.Result();
    }

    /// <summary>The trimmed title, or <see cref="DefaultTitle"/> when none was given.</summary>
    public static string TitleOf(StartThread cmd) => string.IsNullOrWhiteSpace(cmd.Title) ? DefaultTitle : cmd.Title.Trim();

    /// <summary>Starts a chat in the room, started by the caller, in the endpoint's one commit. 201 with its location and <see cref="ThreadCreated"/>.</summary>
    [WolverinePost("/api/rooms/{roomId}/threads")]
    public static (IResult, IStartStream) Post(StartThread cmd, [NotBody] Room room, [NotBody] Person caller)
    {
        var threadId = Guid.NewGuid();
        return (Results.Created($"/api/threads/{threadId}", new ThreadCreated(threadId)),
            MartenOps.StartStream<ConversationThread>(threadId, new ThreadStarted(threadId, room.Id, room.OrgId, TitleOf(cmd), caller.Id)));
    }
}
