using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// What an admin learns of deleted chats: how many the org deleted in the last <see cref="AdminThreadDeletionsEndpoint.Days"/> days
/// and nothing of which, where or by whom (a chat may have been in a private room, which no admin may see into).
/// </summary>
public sealed record ThreadDeletionTotal(int Days, int Chats);

public static class AdminThreadDeletionsEndpoint
{
    /// <summary>How far back the total counts.</summary>
    public const int Days = 30;

    /// <summary>The number of chats the caller's org deleted in the last <see cref="Days"/> days: one number, no rows. The caller is the caller middleware's.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/thread-deletions")]
    public static async Task<ThreadDeletionTotal> Get([NotBody] Person caller, IQuerySession session, TimeProvider clock, CancellationToken ct)
    {
        var since = clock.GetUtcNow().AddDays(-Days);
        var chats = await session.Query<ThreadDeletion>().CountAsync(d => d.OrgId == caller.OrgId && d.RequestedAt >= since, ct);
        return new ThreadDeletionTotal(Days, chats);
    }
}
