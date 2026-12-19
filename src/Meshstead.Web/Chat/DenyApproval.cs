using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class DenyApprovalEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue for
    /// someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// Declines a waiting tool call: it never runs, and the agent is told who declined it. 204, a 404 problem for someone not in the
    /// room (<see cref="LoadAsync"/>), or see <see cref="ApprovalDecisions"/> for 403, 404 and 409.
    /// </summary>
    // Idiom deviation: IResult, because the verdict is decided inside the write (ApprovalDecisions, default 2 of plan
    // 2026-11-16-idiom-cleanup-2); see the deviation there.
    [WolverinePost("/api/threads/{threadId}/approvals/{turnId}/{callId}/deny")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, string callId, [NotBody] Person caller,
        IDocumentStore store, TurnWriter writer, ITurnNotifier notifier, TurnSettings settings, TimeProvider clock,
        ILoggerFactory loggers, IAcpPermissionCoordinator acpCoordinator, CancellationToken ct) =>
        ApprovalDecisions.DecideAsync(false, threadId, turnId, callId, caller, store, writer, notifier, settings, clock,
            loggers.CreateLogger("Meshstead.Approvals"), ct, acpCoordinator: acpCoordinator);
}
