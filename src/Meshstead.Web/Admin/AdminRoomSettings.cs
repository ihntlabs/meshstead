using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's settings for its shared rooms. <see cref="GuestsSeeEarlierFiles"/>: whether a guest who joins a shared room later
/// sees files shared there from a workspace written while no guest was in it (<see cref="Organization.GuestsSeeEarlierFiles"/>).
/// </summary>
public sealed record RoomSettings(bool GuestsSeeEarlierFiles);

public static class AdminRoomSettingsEndpoint
{
    /// <summary>The org's shared-room settings. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/room-settings")]
    public static async Task<RoomSettings> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct)
            ?? throw new InvalidOperationException("The caller's org does not exist.");
        return new RoomSettings(org.GuestsSeeEarlierFiles);
    }
}
