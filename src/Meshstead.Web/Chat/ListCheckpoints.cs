using System.Security.Claims;
using Marten;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListCheckpointsEndpoint
{
    /// <summary>
    /// The thread's checkpoints that the caller may see, newest first, at most ten, each with what the caller may do with
    /// it and what an undo would take with it. A person's own workspace is listed only to that person. 404 unless the
    /// caller is in the thread's room.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/checkpoints")]
    public static async Task<IReadOnlyList<CheckpointView>?> Get(Guid threadId, ClaimsPrincipal user, IQuerySession session,
        CheckpointStore checkpoints, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is not var (thread, _)) return null;

        var listed = await checkpoints.ListForThreadAsync(threadId, new PersonId(caller.Id), ct);
        if (listed.Count == 0) return [];
        var names = await CheckpointAnswers.NamesAsync(session, thread.CircleId, ct);
        return listed.Select(c => CheckpointView.For(c, names)).ToList();
    }
}
