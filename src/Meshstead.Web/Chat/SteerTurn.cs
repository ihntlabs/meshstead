using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record SteerTurnRequest(string? Text);
public sealed record SteerTurnResponse(Guid TurnId, Guid By, string ByName, string Text, DateTimeOffset At);

public static class SteerTurnEndpoint
{
    public const string TextTitle = "A steering note is 1 to 4,000 characters.";
    public const string NotRunningTitle = "This turn has already finished.";

    public static async Task<(ProblemDetails, ConversationThread?, Room?, TurnRecord?)> LoadAsync(
        Guid threadId, Guid turnId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(problem, WolverineContinue.NoProblems))
            return (problem, null, null, null);

        var turn = await session.LoadAsync<TurnRecord>(turnId, ct);
        if (turn is null || turn.ThreadId != threadId || !TurnContextBuilder.Pins(turn.Audience, caller.Id))
            return (Refusals.NotFound(), null, null, null);

        return (WolverineContinue.NoProblems, thread, room, turn);
    }

    public static ProblemDetails Validate(SteerTurnRequest? cmd, [NotBody] Room room, [NotBody] TurnRecord turn)
    {
        if (room.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Text) || cmd.Text.Length > Messages.MaxSteerLength)
            return Refusals.BadRequest(TextTitle);
        if (turn.Status is not (TurnStatus.Started or TurnStatus.AwaitingApproval))
            return Refusals.Conflict(NotRunningTitle);
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/threads/{threadId}/turns/{turnId}/steer")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        Guid threadId,
        Guid turnId,
        SteerTurnRequest cmd,
        [NotBody] Room room,
        [NotBody] Person caller,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var text = cmd.Text!.Trim();
        var (outcome, at, cascade) = await ThreadSteering.SteerTurnAsync(
            session, threadId, room.Id, turnId, caller, text, clock, ct);

        return outcome switch
        {
            SteerTurnOutcome.ThreadNotFound => (TypedResults.Problem(Refusals.NotFound()), []),
            SteerTurnOutcome.TurnNotRunning => (TypedResults.Problem(Refusals.Conflict(NotRunningTitle)), []),
            _ => (TypedResults.Ok(new SteerTurnResponse(turnId, caller.Id, caller.DisplayName, text, at)), cascade),
        };
    }
}
