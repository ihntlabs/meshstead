using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record SetThreadYoloRequest(bool? Yolo);

public sealed record ThreadYoloResponse(bool Active, DateTimeOffset? Until);

public static class SetThreadYoloEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static ProblemDetails Validate(SetThreadYoloRequest? cmd, [NotBody] Room room) =>
        room.Archived ? Refusals.Conflict(RoomAccess.ArchivedTitle)
        : cmd?.Yolo is null ? Refusals.BadRequest("Say whether yolo mode is on.")
        : WolverineContinue.NoProblems;

    [WolverinePut("/api/threads/{threadId}/yolo")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid threadId, SetThreadYoloRequest cmd, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var enabled = cmd.Yolo!.Value;
        var (outcome, until, cascade) = await ThreadYolo.SetAsync(session, threadId, caller, enabled, clock, ct);
        return outcome switch
        {
            ThreadYoloOutcome.NotFound => (TypedResults.Problem(Refusals.NotFound()), []),
            ThreadYoloOutcome.Archived => (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []),
            _ => (TypedResults.Ok(new ThreadYoloResponse(enabled, until)), cascade),
        };
    }
}
