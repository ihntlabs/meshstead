using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class UndoCheckpointEndpoint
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
    /// Puts the turn's workspace back to how it was before the turn's first change, taking every later change with it.
    /// 204; 404 (not in the room, no such checkpoint, one the caller may not see, or already undone); 403 (not theirs to
    /// undo; when others' later changes are in the way, the title names them); 409 (an archived room, or something is still changing the
    /// files); 410 (no undo point is kept); 503 with the sandbox's own words for what became of the files.
    /// </summary>
    // Idiom deviation: IResult, because the verdict is decided inside the write (CheckpointAnswers.AnswerAsync, default 2 of plan
    // 2026-11-16-idiom-cleanup-2); see the deviation there.
    [WolverinePost("/api/threads/{threadId}/checkpoints/{turnId}/undo")]
    public static Task<IResult> Post(Guid threadId, Guid turnId, [NotBody] ConversationThread thread, [NotBody] Person caller, IQuerySession session,
        CheckpointStore checkpoints, CancellationToken ct) =>
        CheckpointAnswers.AnswerAsync(threadId, turnId, caller, thread, session, checkpoints, redo: false, ct);
}
