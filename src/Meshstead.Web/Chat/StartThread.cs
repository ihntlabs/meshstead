using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Chat;

public sealed record StartThread(string? Title);

/// <summary>
/// The 201 for a chat started: its id, and (from <see cref="CreationResponse"/>) its location, which Wolverine also writes as the
/// <c>Location</c> header (skill wolverine-http-fundamentals, "Return type conventions"; owner's default 3: the body's <c>url</c> is
/// additive).
/// </summary>
public sealed record ThreadCreated(Guid ThreadId) : CreationResponse("/api/threads/" + ThreadId);

public static class StartThreadEndpoint
{
    public const string DefaultTitle = "New conversation";
    public const string TitleLengthTitle = "A thread title is at most 200 characters.";

    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with the room
    /// for someone in it, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, caller, ct);

    /// <summary>After the gate, in this order: 409 for an archived room (restore it first); 400 for a title over <see cref="Messages.MaxTitleLength"/> once trimmed.</summary>
    public static ProblemDetails Validate(StartThread cmd, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (TitleOf(cmd).Length > Messages.MaxTitleLength) return Refusals.BadRequest(TitleLengthTitle);
        return WolverineContinue.NoProblems;
    }

    /// <summary>The trimmed title, or <see cref="DefaultTitle"/> when none was given.</summary>
    public static string TitleOf(StartThread cmd) => string.IsNullOrWhiteSpace(cmd.Title) ? DefaultTitle : cmd.Title.Trim();

    /// <summary>Starts a chat in the room, started by the caller, in the endpoint's one commit. 201 with its location and <see cref="ThreadCreated"/>.</summary>
    [WolverinePost("/api/rooms/{roomId}/threads")]
    public static (ThreadCreated, IStartStream) Post(StartThread cmd, [NotBody] Room room, [NotBody] Person caller)
    {
        var threadId = Guid.NewGuid();
        return (new ThreadCreated(threadId),
            MartenOps.StartStream<ConversationThread>(threadId, new ThreadStarted(threadId, room.Id, room.OrgId, TitleOf(cmd), caller.Id, OutsideTracked: true)));
    }
}
