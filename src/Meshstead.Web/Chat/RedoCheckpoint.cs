using System.Security.Claims;
using Marten;
using Meshstead.Tools;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class RedoCheckpointEndpoint
{
    /// <summary>
    /// Puts back what the undo of the turn's changes removed. Only the workspace's latest undo, and only while nothing has
    /// changed the files since. 204; 404 as for undo, or not undone; 403 (not theirs to redo, or the title says why the
    /// workspace no longer allows it); 409, 410 and 503 as for undo.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/checkpoints/{turnId}/redo")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, ClaimsPrincipal user, IQuerySession session, CheckpointStore checkpoints,
        CancellationToken ct) =>
        CheckpointAnswers.AnswerAsync(threadId, turnId, user, session, checkpoints, redo: true, ct);
}
