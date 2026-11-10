using Marten;

namespace Porchlight.Circles;

/// <summary>Builds a <see cref="CircleSnapshot"/> from the current Circle, Person and Room documents.</summary>
public sealed class MartenCircleSnapshotSource(IQuerySession session) : ICircleSnapshotSource
{
    public async Task<CircleSnapshot> GetAsync(CircleId id, CancellationToken ct)
    {
        var circle = await session.LoadAsync<Circle>(id.Value, ct);
        if (circle is null)
        {
            // Unknown circle: nobody is in it, so nothing is visible.
            return new CircleSnapshot(id, new Dictionary<PersonId, CircleRole>(),
                new Dictionary<RoomId, IReadOnlySet<PersonId>>(), []);
        }

        var people = await session.Query<Person>().Where(p => p.CircleId == id.Value).ToListAsync(ct);

        // Rooms arrive in Task 7; until then no room has members.
        var roomMembers = new Dictionary<RoomId, IReadOnlySet<PersonId>>();

        return new CircleSnapshot(
            id,
            people.ToDictionary(p => new PersonId(p.Id), p => p.Role),
            roomMembers,
            circle.TagRules.Select(r => r.ToRule()).ToList());
    }
}
