using System.Security.Claims;
using Marten;
using Meshstead.Tools;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class UndoCheckpointEndpoint
{
    /// <summary>
    /// Puts the turn's workspace back to how it was before the turn's first change, taking every later change with it.
    /// 204; 404 (not in the room, no such checkpoint, one the caller may not see, or already undone); 403 (not theirs to
    /// undo; when others' later changes are in the way, the title names them); 409 (something is still changing the
    /// files); 410 (no undo point is kept); 503 with the sandbox's own words for what became of the files.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/checkpoints/{turnId}/undo")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, ClaimsPrincipal user, IQuerySession session, CheckpointStore checkpoints,
        CancellationToken ct) =>
        CheckpointAnswers.AnswerAsync(threadId, turnId, user, session, checkpoints, redo: false, ct);
}
