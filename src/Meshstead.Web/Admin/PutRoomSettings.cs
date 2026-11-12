using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class PutRoomSettingsEndpoint
{
    /// <summary>
    /// Replaces the org's shared-room settings. Takes effect at once: every fetch, listing and live file is decided against the
    /// org as it is now.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/room-settings"), EmptyResponse]
    public static async Task Put(RoomSettings settings, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct)
            ?? throw new InvalidOperationException("The caller's org does not exist.");
        org.GuestsSeeEarlierFiles = settings.GuestsSeeEarlierFiles;
        session.Store(org);
    }
}
