using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Web;

/// <summary>
/// Gives every shared room from before ownership an owner and joined dates. Run once at startup; a second run changes
/// nothing, because a room with an owner is never touched.
/// </summary>
public static class RoomUpgrade
{
    /// <summary>
    /// A shared room with no owner gets the admin with the lowest person id among those listed in it, else the org's
    /// fallback admin (who does not join the room). Each listed person's joined date is now plus their list index in
    /// ticks, so the list order, which is all the old data has, becomes seniority. Private rooms are left alone.
    /// Returns how many rooms it changed. An org with no admin at all throws (<see cref="RoomOwnership.FallbackAdmin"/>).
    /// </summary>
    public static async Task<int> RunAsync(IDocumentStore store, TimeProvider clock, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var rooms = await session.Query<Room>()
            .Where(r => r.Kind == RoomKind.Shared && r.Owner == null)
            .ToListAsync(ct);
        if (rooms.Count == 0) return 0;

        var orgIds = rooms.Select(r => r.OrgId).Distinct().ToList();
        var people = await session.Query<Person>().Where(p => orgIds.Contains(p.OrgId)).ToListAsync(ct);
        var byOrg = people.GroupBy(p => p.OrgId).ToDictionary(g => g.Key, g => g.ToList());
        var admins = people.Where(p => p.Role == OrgRole.Admin).Select(p => p.Id).ToHashSet();

        var now = clock.GetUtcNow();
        foreach (var room in rooms)
        {
            room.Owner = room.People.Where(admins.Contains).Order().Select(p => (Guid?)p).FirstOrDefault()
                ?? RoomOwnership.FallbackAdmin(byOrg.GetValueOrDefault(room.OrgId) ?? []);
            for (var i = 0; i < room.People.Count; i++)
                RoomOwnership.Join(room, room.People[i], now.AddTicks(i));
            session.Store(room);
        }

        await session.SaveChangesAsync(ct);
        return rooms.Count;
    }
}

/// <summary>Runs <see cref="RoomUpgrade"/> once at startup, after Marten has made the schema.</summary>
public sealed class RoomUpgradeStartup(IDocumentStore store, TimeProvider clock) : IHostedService
{
    public async Task StartAsync(CancellationToken ct) => await RoomUpgrade.RunAsync(store, clock, ct);

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
