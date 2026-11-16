using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListCheckpointsEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat for someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller
    /// middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// The thread's checkpoints that the caller may see, newest first, at most ten, each with what the caller may do with
    /// it and what an undo would take with it. A person's own workspace is listed only to that person. A 404 problem (from
    /// <see cref="LoadAsync"/>) unless the caller is in the thread's room.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/checkpoints")]
    public static async Task<IReadOnlyList<CheckpointView>> Get(Guid threadId, [NotBody] ConversationThread thread, [NotBody] Person caller,
        IQuerySession session, CheckpointStore checkpoints, CancellationToken ct)
    {
        var listed = await checkpoints.ListForThreadAsync(threadId, new PersonId(caller.Id), ct);
        if (listed.Count == 0) return [];
        var names = await CheckpointAnswers.NamesAsync(session, thread.OrgId, ct);
        return listed.Select(c => CheckpointView.For(c, names)).ToList();
    }
}
