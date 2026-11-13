using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

/// <summary>Who owns a shared room, and who takes over when the owner goes (lifecycle design: ownership and succession).</summary>
public class RoomOwnershipTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static Guid Id(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");

    private static Room RoomOf(Guid owner, params Guid[] people) => new()
    {
        Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Kind = RoomKind.Shared, Name = "Family", Owner = owner,
        People = [.. people],
        JoinedAt = people.Select((p, i) => (p, i)).ToDictionary(x => x.p, x => T0.AddDays(x.i)),
    };

    private static Dictionary<PersonId, OrgRole> Roles(params (Guid Person, OrgRole Role)[] roles) =>
        roles.ToDictionary(r => new PersonId(r.Person), r => r.Role);

    [Fact]
    public void the_longest_standing_member_takes_over()
    {
        // Neither the list order nor the ids favour the second member: only the dates do.
        var (owner, second, third) = (Id(1), Id(3), Id(2));
        var room = RoomOf(owner, owner, third, second); // listed out of order: the dates decide, not the list
        room.JoinedAt[owner] = T0;
        room.JoinedAt[second] = T0.AddDays(1);
        room.JoinedAt[third] = T0.AddDays(2);
        var roles = Roles((owner, OrgRole.Member), (second, OrgRole.Member), (third, OrgRole.Member));
        var fallback = Id(99);

        RoomOwnership.Remove(room, owner);
        var next = RoomOwnership.HandOn(room, owner, roles, fallback);

        next.ShouldBe(second);
        room.Owner.ShouldBe(second);
    }

    [Fact]
    public void a_tie_breaks_by_person_id()
    {
        var (owner, low, high) = (Id(1), Id(2), Id(3));
        var room = RoomOf(owner, owner, high, low); // list order must not decide it
        room.JoinedAt[low] = T0.AddDays(5);
        room.JoinedAt[high] = T0.AddDays(5);
        var roles = Roles((owner, OrgRole.Member), (low, OrgRole.Member), (high, OrgRole.Member));

        RoomOwnership.Remove(room, owner);
        RoomOwnership.HandOn(room, owner, roles, Id(99)).ShouldBe(low);
    }

    [Fact]
    public void the_one_leaving_is_never_chosen_even_while_still_listed()
    {
        var (owner, other) = (Id(1), Id(2));
        var room = RoomOf(owner, owner, other); // the owner is the earliest member and still listed, as a member
        var roles = Roles((owner, OrgRole.Member), (other, OrgRole.Member));

        RoomOwnership.HandOn(room, owner, roles, Id(99)).ShouldBe(other);
    }

    [Fact]
    public void a_guest_is_never_chosen()
    {
        var (owner, guest, admin) = (Id(1), Id(2), Id(99));
        var room = RoomOf(owner, owner, guest);
        var roles = Roles((owner, OrgRole.Member), (guest, OrgRole.Guest), (admin, OrgRole.Admin));

        RoomOwnership.Remove(room, owner);
        var next = RoomOwnership.HandOn(room, owner, roles, admin);

        next.ShouldBe(admin);
        room.Owner.ShouldBe(admin);
        room.People.ShouldNotContain(admin); // the fallback owns the room without joining it
        room.JoinedAt.ShouldNotContainKey(admin);
        room.People.ShouldBe([guest]);
    }

    [Fact]
    public void a_guest_who_joined_earlier_is_passed_over_for_a_later_member()
    {
        var (owner, guest, member) = (Id(1), Id(2), Id(3));
        var room = RoomOf(owner, owner, guest, member);
        var roles = Roles((owner, OrgRole.Member), (guest, OrgRole.Guest), (member, OrgRole.Member));

        RoomOwnership.Remove(room, owner);
        RoomOwnership.HandOn(room, owner, roles, Id(99)).ShouldBe(member);
    }

    [Fact]
    public void handing_on_from_someone_who_is_not_the_owner_changes_nothing()
    {
        var (owner, other) = (Id(1), Id(2));
        var room = RoomOf(owner, owner, other);
        var roles = Roles((owner, OrgRole.Member), (other, OrgRole.Member));

        RoomOwnership.Remove(room, other);
        RoomOwnership.HandOn(room, other, roles, Id(99)).ShouldBeNull();

        room.Owner.ShouldBe(owner);
    }

    [Fact]
    public void making_the_owner_a_guest_passes_ownership_on()
    {
        var (owner, next) = (Id(1), Id(2));
        var room = RoomOf(owner, owner, next);

        // Control: still a member, so they may own the room and there is nothing to hand on.
        var asMember = Roles((owner, OrgRole.Member), (next, OrgRole.Member));
        RoomOwnership.CanOwn(room, owner, asMember).ShouldBeTrue();

        // Now a guest, still listed in the room.
        var asGuest = Roles((owner, OrgRole.Guest), (next, OrgRole.Member));
        RoomOwnership.CanOwn(room, owner, asGuest).ShouldBeFalse();
        RoomOwnership.HandOn(room, owner, asGuest, Id(99)).ShouldBe(next);
        room.Owner.ShouldBe(next);
        room.People.ShouldContain(owner); // they stay in the room as a guest
    }

    [Fact]
    public void someone_outside_the_room_cannot_own_it()
    {
        var (owner, outsider) = (Id(1), Id(2));
        var room = RoomOf(owner, owner);
        RoomOwnership.CanOwn(room, outsider, Roles((owner, OrgRole.Member), (outsider, OrgRole.Admin))).ShouldBeFalse();
    }

    [Fact]
    public void joining_never_moves_an_existing_date()
    {
        var (owner, member) = (Id(1), Id(2));
        var room = RoomOf(owner, owner, member);
        var original = room.JoinedAt[member];

        RoomOwnership.Join(room, member, T0.AddYears(1));
        room.JoinedAt[member].ShouldBe(original);
        room.People.Count(p => p == member).ShouldBe(1);

        var newcomer = Id(3);
        RoomOwnership.Join(room, newcomer, T0.AddYears(1));
        room.People.ShouldContain(newcomer);
        room.JoinedAt[newcomer].ShouldBe(T0.AddYears(1));
    }

    [Fact]
    public void removing_takes_the_person_from_the_list_and_the_dates()
    {
        var (owner, member) = (Id(1), Id(2));
        var room = RoomOf(owner, owner, member);

        RoomOwnership.Remove(room, member);

        room.People.ShouldBe([owner]);
        room.JoinedAt.ShouldNotContainKey(member);
    }

    [Fact]
    public void the_fallback_admin_is_the_earliest_created()
    {
        var (older, newer, member, undated) = (Id(5), Id(1), Id(2), Id(9));
        Person P(Guid id, OrgRole role, DateTimeOffset? at) => new() { Id = id, Role = role, CreatedAt = at };

        // The member is the earliest created of all, but is not an admin.
        var people = new[] { P(newer, OrgRole.Admin, T0.AddDays(10)), P(member, OrgRole.Member, T0), P(older, OrgRole.Admin, T0.AddDays(2)) };
        RoomOwnership.FallbackAdmin(people).ShouldBe(older);

        // A person from before dates were kept sorts first.
        RoomOwnership.FallbackAdmin([.. people, P(undated, OrgRole.Admin, null)]).ShouldBe(undated);

        // Ties break by id, ascending.
        RoomOwnership.FallbackAdmin([P(older, OrgRole.Admin, T0), P(newer, OrgRole.Admin, T0)]).ShouldBe(newer);

        // No admin at all is an error, not a guess.
        Should.Throw<InvalidOperationException>(() => RoomOwnership.FallbackAdmin([P(member, OrgRole.Member, T0)]));
    }
}
