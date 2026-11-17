using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class PutRoomSettingsEndpoint
{
    /// <summary>
    /// The caller's org, which the settings belong to (the caller is the caller middleware's, <c>[NotBody] Person caller</c>). It always
    /// exists for a signed-in caller; were it gone, the request fails (a 500), as it always has.
    /// </summary>
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    /// <summary>
    /// Replaces the org's shared-room settings, stored in the endpoint's one commit (<see cref="Storage.Store{T}"/>). Takes effect at
    /// once: every fetch, listing and live file is decided against the org as it is now. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/room-settings"), EmptyResponse]
    public static Store<Organization> Put(RoomSettings settings, [NotBody] Organization org)
    {
        org.GuestsSeeEarlierFiles = settings.GuestsSeeEarlierFiles;
        return Storage.Store(org);
    }
}
