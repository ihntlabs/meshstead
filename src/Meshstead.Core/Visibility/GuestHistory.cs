using Meshstead.Orgs;

namespace Meshstead;

/// <summary>
/// Who a thing's turn spoke to, and the moment from which a guest must have been in the room to read what the turn wrote
/// (the turn's start). <see cref="Audience"/> is null for a turn with no stored audience, <see cref="From"/> null for one with
/// no start time: either one means no guest may read the thing.
/// </summary>
public sealed record TurnWitness(IReadOnlyCollection<Guid>? Audience, DateTimeOffset? From)
{
    /// <summary>A turn nothing is known about (no record, no audience, no start): read by no guest.</summary>
    public static TurnWitness Unknown { get; } = new(null, null);
}

/// <summary>
/// What a guest of a shared room may read of its history (spec §3.6). Pure: every answer is a function of its arguments, so each
/// reader of history asks it and no route decides for itself. It only narrows what <see cref="VisibilityPolicy"/> already allows.
/// <para>
/// A member, an admin, and anyone in a private room are not held back (today's checks decide). A guest reads, by time, a person's
/// message, a job's post, a chat's title and a room notice made at or after their join time in that room; anything a turn wrote
/// only when the guest was in the turn's audience and had been in the room since before the turn started. A guest with no join time
/// reads nothing earlier, and a person the org does not know counts as a guest. A room the snapshot does not know is read by no guest.
/// </para>
/// </summary>
public static class GuestHistory
{
    /// <summary>
    /// The earliest moment <paramref name="person"/> may read in <paramref name="room"/>: null when no rule applies (a member or an
    /// admin of the org, or a private room: one the snapshot knows that has no join entry); <see cref="DateTimeOffset.MaxValue"/>
    /// (nothing at all: no moment is early enough) for a person the org does not know, a guest with no join time or not listed in the
    /// room, a room the snapshot does not know (being deleted, another org's, or no room at all), or a snapshot built without join
    /// times; otherwise the guest's join time in this room.
    /// </summary>
    public static DateTimeOffset? Since(OrgSnapshot org, RoomId room, PersonId person)
    {
        // A person the org does not know is held back like a guest with no join time: fail closed.
        if (!org.People.TryGetValue(person, out var role)) return DateTimeOffset.MaxValue;
        if (role != OrgRole.Guest) return null;

        // A snapshot built without join times knows none: every guest reads as new, in every room.
        if (org.GuestJoins is null) return DateTimeOffset.MaxValue;

        // A room with no entry is private, and the guest's own, only when the snapshot knows it. A room it does not know (being
        // deleted, another org's, or not a room) reads nothing: the exemption is for private rooms alone.
        if (!org.GuestJoins.TryGetValue(room, out var joins)) return org.RoomMembers.ContainsKey(room) ? null : DateTimeOffset.MaxValue;

        // Listed with no time, or not listed at all: nothing earlier, never the oldest possible.
        return joins.TryGetValue(person, out var at) && at is { } joined ? joined : DateTimeOffset.MaxValue;
    }

    /// <summary>
    /// May <paramref name="viewer"/> read a thing made at <paramref name="at"/> in <paramref name="room"/>? <paramref name="writtenBy"/>
    /// null is a person's or a job's thing (by time); otherwise a turn wrote it, and the viewer must be in the turn's audience and
    /// have joined at or before its start, as well as at or before <paramref name="at"/>.
    /// </summary>
    public static bool MayRead(PersonId viewer, RoomId room, DateTimeOffset at, TurnWitness? writtenBy, OrgSnapshot org)
    {
        if (Since(org, room, viewer) is not { } since) return true;
        if (at < since) return false;
        if (writtenBy is null) return true;

        // A turn's work: the viewer was spoken to, and was in the room before the turn began.
        return writtenBy.Audience is { } audience && audience.Contains(viewer.Value)
            && writtenBy.From is { } from && since <= from;
    }

    /// <summary>
    /// Every person in <paramref name="audience"/> may read it (<see cref="MayRead"/>). An empty audience answers true, unlike
    /// <see cref="VisibilityPolicy.UsableFor"/>, which lets an empty audience use nothing: use this rule together with that one,
    /// never alone.
    /// </summary>
    public static bool MayAllRead(IReadOnlySet<PersonId> audience, RoomId room, DateTimeOffset at, TurnWitness? writtenBy, OrgSnapshot org)
        => audience.All(p => MayRead(p, room, at, writtenBy, org));

    /// <summary>Is <paramref name="person"/> to be spoken to by a turn whose message was posted at <paramref name="messageAt"/>? A guest only if they had joined by then.</summary>
    public static bool Hears(PersonId person, RoomId room, DateTimeOffset messageAt, OrgSnapshot org)
        => MayRead(person, room, messageAt, null, org);

    /// <summary>Someone in <paramref name="audience"/> is held back by a join time (a guest, or a person the org does not know).</summary>
    public static bool AnyGuest(IReadOnlySet<PersonId> audience, RoomId room, OrgSnapshot org)
        => audience.Any(p => Since(org, room, p) is not null);

    /// <summary>The latest <see cref="Since"/> among <paramref name="audience"/>, or null when none is held back: what a read's SQL may narrow by.</summary>
    public static DateTimeOffset? LatestSince(IReadOnlySet<PersonId> audience, RoomId room, OrgSnapshot org)
    {
        DateTimeOffset? latest = null;
        foreach (var person in audience)
            if (Since(org, room, person) is { } since && (latest is null || since > latest)) latest = since;
        return latest;
    }
}
