using System.Security.Claims;
using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Turns;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class DenyApprovalEndpoint
{
    /// <summary>
    /// Declines a waiting tool call: it never runs, and the agent is told who declined it. 204, or see
    /// <see cref="ApprovalDecisions"/> for 403, 404 and 409.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/approvals/{turnId}/{callId}/deny")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, string callId, ClaimsPrincipal user, IQuerySession session,
        IDocumentStore store, TurnWriter writer, ITurnNotifier notifier, TurnSettings settings, TimeProvider clock,
        ILoggerFactory loggers, CancellationToken ct) =>
        ApprovalDecisions.DecideAsync(false, threadId, turnId, callId, user, session, store, writer, notifier, settings, clock,
            loggers.CreateLogger("Meshstead.Approvals"), ct);
}
