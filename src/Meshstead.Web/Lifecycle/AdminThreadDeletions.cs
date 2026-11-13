using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// One deleted chat as the list answers it: ids, times and counts, never a title or text. A copy of <see cref="ThreadDeletion"/>
/// that is the wire's own, so a field added to the stored document reaches no client until it is added here.
/// </summary>
public sealed record ThreadDeletionRow(Guid Id, Guid OrgId, Guid RoomId, Guid RequestedBy, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt,
    bool ClearedWorkspace, bool ForgotLearned, int Messages, int Turns)
{
    public static ThreadDeletionRow Of(ThreadDeletion d) =>
        new(d.Id, d.OrgId, d.RoomId, d.RequestedBy, d.RequestedAt, d.CompletedAt, d.ClearedWorkspace, d.ForgotLearned, d.Messages, d.Turns);
}

public static class AdminThreadDeletionsEndpoint
{
    /// <summary>The org's deleted chats, newest first, at most 200: ids, times and counts, never a title or text.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/thread-deletions")]
    public static async Task<IReadOnlyList<ThreadDeletionRow>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var deletions = await session.Query<ThreadDeletion>()
            .Where(d => d.OrgId == caller.OrgId)
            .OrderByDescending(d => d.RequestedAt)
            .Take(200)
            .ToListAsync(ct);
        return [.. deletions.Select(ThreadDeletionRow.Of)];
    }
}
