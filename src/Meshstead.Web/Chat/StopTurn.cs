using Marten;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Mcp;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class StopTurnEndpoint
{
    /// <summary>The member gate, as Send away's: a continue for someone in the chat's room, otherwise a 404 with the fixed body.</summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// Anyone in the chat may stop the turn running in it, named or listening (<see cref="ConversationThread.StopReason"/>): it makes no
    /// further model call, its calls not yet sent are refused, and it passes "stopped". Each card it waits on is sent an
    /// <see cref="ExpireApproval"/> ("stopped"), decided by its handler under the lock. A call already running finishes first. A 204 that
    /// writes nothing for a turn that is not this chat's, has not started or has ended, or is already stopped. Locked here, after the
    /// gate, as Send away is, for the same reason (see <see cref="SendAwayEndpoint"/>).
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/turns/{turnId}/stop")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, Guid turnId, [NotBody] Room room, [NotBody] Person caller,
        IDocumentSession session, IMcpElicitationCoordinator elicitationCoordinator, INodeBridge nodeBridge,
        IAcpPermissionCoordinator acpCoordinator, A2aTurnCancellationRegistry a2aCancellation, TimeProvider clock, CancellationToken ct)
    {
        var (found, _, cascade) = await ThreadStopping.StopTurnAsync(session, threadId, turnId, caller.Id, clock, ct);
        if (!found) return (TypedResults.Problem(Refusals.NotFound()), []);
        elicitationCoordinator.CancelForTurn(turnId);
        foreach (var exp in cascade.OfType<ExpireApproval>())
            await acpCoordinator.NotifyServerDecisionAsync(turnId, exp.CallId, false, "deny", ct);
        await a2aCancellation.CancelAsync(turnId, ct);
        await nodeBridge.CancelForTurnAsync(turnId, "Turn stopped.", ct);
        return (TypedResults.NoContent(), cascade);
    }
}
