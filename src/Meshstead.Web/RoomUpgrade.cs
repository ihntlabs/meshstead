using Marten;
using Marten.Schema;
using Microsoft.Extensions.Logging;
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
    /// Returns how many rooms it changed. A room whose org has no admin at all is skipped untouched (no owner, no dates,
    /// not counted) and logged by room id, so it is tried again next start and never stops the others or the host.
    /// </summary>
    public static async Task<int> RunAsync(IDocumentStore store, TimeProvider clock, CancellationToken ct, ILogger? log = null)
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
        var changed = 0;
        foreach (var room in rooms)
        {
            var orgPeople = byOrg.GetValueOrDefault(room.OrgId) ?? [];
            var owner = room.People.Where(admins.Contains).Order().Select(p => (Guid?)p).FirstOrDefault()
                ?? (orgPeople.Any(p => p.Role == OrgRole.Admin) ? RoomOwnership.FallbackAdmin(orgPeople) : null);
            if (owner is null)
            {
                log?.LogWarning("Room {RoomId} has no owner and its org has no admin to give it to; skipped.", room.Id);
                continue;
            }

            room.Owner = owner;
            for (var i = 0; i < room.People.Count; i++)
                RoomOwnership.Join(room, room.People[i], now.AddTicks(i));
            session.Store(room);
            changed++;
        }

        await session.SaveChangesAsync(ct);
        return changed;
    }
}

/// <summary>Runs <see cref="RoomUpgrade"/> during Marten initial data population, after Marten has made the schema.</summary>
public sealed class RoomUpgradeInitialData(TimeProvider clock, ILogger<RoomUpgradeInitialData> log) : IInitialData
{
    public async Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        await RoomUpgrade.RunAsync(store, clock, cancellation, log);
}
