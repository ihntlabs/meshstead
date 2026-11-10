using Porchlight.Circles;

namespace Porchlight;

/// <summary>
/// The one visibility rule (spec §4). Fails closed: an unknown person, room, circle or an
/// unparseable scope id is never visible, and an empty audience can use nothing.
/// </summary>
public static class VisibilityPolicy
{
    public static bool CanSee(PersonId viewer, Visibility v, CircleSnapshot c)
    {
        // 1. A viewer not in the circle sees nothing.
        if (!c.People.TryGetValue(viewer, out var role)) return false;

        // 2. Every tag with a matching rule requires the viewer to be on that rule's list.
        foreach (var tag in v.Tags)
        {
            foreach (var rule in c.TagRules)
            {
                if (string.Equals(rule.Tag, tag, StringComparison.OrdinalIgnoreCase)
                    && !rule.VisibleOnlyTo.Contains(viewer))
                    return false;
            }
        }

        // 3. By scope.
        var shared = v.SharedWith.Contains(viewer);
        switch (v.Scope.Kind)
        {
            case ScopeKind.Person:
                return (Guid.TryParse(v.Scope.Id, out var personId) && new PersonId(personId) == viewer) || shared;

            case ScopeKind.Room:
                if (shared) return true;
                return Guid.TryParse(v.Scope.Id, out var roomId)
                    && c.RoomMembers.TryGetValue(new RoomId(roomId), out var members)
                    && members.Contains(viewer);

            case ScopeKind.Circle:
                return Guid.TryParse(v.Scope.Id, out var circleId)
                    && new CircleId(circleId) == c.Id
                    && (role != CircleRole.Guest || v.GuestVisible);

            case ScopeKind.Agent:
                return shared;

            default:
                return false;
        }
    }

    /// <summary>A record is usable in a turn only if every person in the (non-empty) audience may see it.</summary>
    public static bool UsableFor(IReadOnlySet<PersonId> audience, Visibility v, CircleSnapshot c) =>
        audience.Count > 0 && audience.All(p => CanSee(p, v, c));
}
