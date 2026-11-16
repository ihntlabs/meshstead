using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class RedoCheckpointEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat and its own room for someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the
    /// caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>After the gate: 409 for an archived room (<see cref="CheckpointAnswers.Writable"/>).</summary>
    public static ProblemDetails Validate([NotBody] Room room) => CheckpointAnswers.Writable(room);

    /// <summary>
    /// Puts back what the undo of the turn's changes removed. Only the workspace's latest undo, and only while nothing has
    /// changed the files since. 204; 404 as for undo, or not undone; 403 (not theirs to redo, or the title says why the
    /// workspace no longer allows it); 409, 410 and 503 as for undo.
    /// </summary>
    // Idiom deviation: IResult, because the verdict is decided inside the write (CheckpointAnswers.AnswerAsync, default 2 of plan
    // 2026-11-16-idiom-cleanup-2); see the deviation there.
    [WolverinePost("/api/threads/{threadId}/checkpoints/{turnId}/redo")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, [NotBody] ConversationThread thread, [NotBody] Person caller, IQuerySession session,
        CheckpointStore checkpoints, CancellationToken ct) =>
        CheckpointAnswers.AnswerAsync(threadId, turnId, caller, thread, session, checkpoints, redo: true, ct);
}
