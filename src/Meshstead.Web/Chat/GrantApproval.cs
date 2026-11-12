using System.Security.Claims;
using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Turns;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class GrantApprovalEndpoint
{
    /// <summary>
    /// Approves a waiting tool call: it is sent to run, as its owner, for exactly what was approved. <paramref name="mode"/>
    /// is how far the approval reaches: <c>once</c> (when absent), <c>turn</c> (this call and the turn's later calls with the
    /// same tool, target and turn key) or <c>always</c> (this call, and a standing rule for the asker's later calls with the same
    /// tool, target and standing key). 204, 400 for any other mode, or see
    /// <see cref="ApprovalDecisions"/> for 400, 403, 404 and 409.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/approvals/{turnId}/{callId}/grant")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, string callId, string? mode, ClaimsPrincipal user, IQuerySession session,
        IDocumentStore store, TurnWriter writer, ITurnNotifier notifier, TurnSettings settings, TimeProvider clock,
        ILoggerFactory loggers, CancellationToken ct)
    {
        ApprovalMode? asked = mode switch
        {
            null or "once" => ApprovalMode.Once,
            "turn" => ApprovalMode.Turn,
            "always" => ApprovalMode.Always,
            _ => null,
        };
        if (asked is not { } reach)
            return Task.FromResult(Results.Problem(statusCode: 400, title: "The mode is once, turn or always."));
        return ApprovalDecisions.DecideAsync(true, threadId, turnId, callId, user, session, store, writer, notifier, settings, clock,
            loggers.CreateLogger("Meshstead.Approvals"), ct, reach);
    }
}
