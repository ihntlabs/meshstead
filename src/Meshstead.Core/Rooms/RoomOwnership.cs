using Meshstead.Orgs;

namespace Meshstead.Rooms;

/// <summary>
/// Who owns a shared room and who takes over. Pure functions over <see cref="Room"/>: the caller loads and saves it.
/// </summary>
public static class RoomOwnership
{
    /// <summary>
    /// Adds the person to the room when absent, and records when. An existing date never moves. (<see cref="HandOn"/>
    /// reads a missing date as oldest while this stamps <paramref name="at"/>; a listed person without a date is only
    /// reachable before the startup upgrade.)
    /// </summary>
    public static void Join(Room room, Guid person, DateTimeOffset at)
    {
        if (!room.People.Contains(person)) room.People.Add(person);
        room.JoinedAt.TryAdd(person, at);
    }

    public static void Remove(Room room, Guid person)
    {
        room.People.Remove(person);
        room.JoinedAt.Remove(person);
    }

    /// <summary>
    /// When <paramref name="leaving"/> owns the room, passes it to the member (not <paramref name="leaving"/>) who joined
    /// earliest, ties by person id ascending; with none, to <paramref name="fallbackAdmin"/>, who does not join the room.
    /// Returns the new owner, or null when <paramref name="leaving"/> did not own it. Call it after <see cref="Remove"/>.
    /// A listed person the org does not know (no role, or a role this build does not define) is never chosen.
    /// </summary>
    public static Guid? HandOn(Room room, Guid leaving, IReadOnlyDictionary<PersonId, OrgRole> roles, Guid fallbackAdmin)
    {
        if (room.Owner != leaving) return null;

        var next = room.People
            .Where(p => p != leaving && IsOwnerGrade(p, roles))
            .OrderBy(p => room.JoinedAt.TryGetValue(p, out var at) ? at : DateTimeOffset.MinValue)
            .ThenBy(p => p)
            .Select(p => (Guid?)p)
            .FirstOrDefault();

        room.Owner = next ?? fallbackAdmin;
        return room.Owner;
    }

    /// <summary>The admin created earliest (people from before dates were kept first), ties by id.</summary>
    public static Guid FallbackAdmin(IEnumerable<Person> orgPeople) =>
        orgPeople
            .Where(p => p.Role == OrgRole.Admin)
            .OrderBy(p => p.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenBy(p => p.Id)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefault()
        ?? throw new InvalidOperationException("The org has no admin to fall back on.");

    /// <summary>Whether the person may be this room's owner: listed in it and known to the org.</summary>
    public static bool CanOwn(Room room, Guid person, IReadOnlyDictionary<PersonId, OrgRole> roles) =>
        room.People.Contains(person) && IsOwnerGrade(person, roles);

    /// <summary>Known to the org: listed in <paramref name="roles"/> with a role this build defines (the callers read the roles from the
    /// people's documents, not the snapshot, so an unknown stored role is refused here).</summary>
    private static bool IsOwnerGrade(Guid person, IReadOnlyDictionary<PersonId, OrgRole> roles) =>
        roles.TryGetValue(new PersonId(person), out var role) && Enum.IsDefined(role);
}
