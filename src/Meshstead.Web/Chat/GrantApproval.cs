using System.Security.Claims;
using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Turns;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class GrantApprovalEndpoint
{
    /// <summary>
    /// Approves a waiting tool call: it is sent to run, as its owner, for exactly what was approved. 204, or see
    /// <see cref="ApprovalDecisions"/> for 403, 404 and 409.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/approvals/{turnId}/{callId}/grant")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, string callId, ClaimsPrincipal user, IQuerySession session,
        IDocumentStore store, TurnWriter writer, ITurnNotifier notifier, TurnSettings settings, TimeProvider clock,
        ILoggerFactory loggers, CancellationToken ct) =>
        ApprovalDecisions.DecideAsync(true, threadId, turnId, callId, user, session, store, writer, notifier, settings, clock,
            loggers.CreateLogger("Meshstead.Approvals"), ct);
}
