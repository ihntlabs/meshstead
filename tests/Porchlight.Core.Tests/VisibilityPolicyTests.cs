using Porchlight.Circles;

namespace Porchlight.Core.Tests;

/// <summary>Unit layer of the leak suite: the visibility rule (spec §4).</summary>
public class VisibilityPolicyTests
{
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly PersonId Gus = new(Guid.NewGuid());
    private static readonly CircleId C = new(Guid.NewGuid());
    private static readonly RoomId G = new(Guid.NewGuid());
    private static readonly RoomId PJ = new(Guid.NewGuid());

    private static CircleSnapshot Snapshot(IEnumerable<PersonId>? groupMembers = null) => new(
        C,
        new Dictionary<PersonId, CircleRole>
        {
            [Jeff] = CircleRole.Admin,
            [Amanda] = CircleRole.Member,
            [Gus] = CircleRole.Guest,
        },
        new Dictionary<RoomId, IReadOnlySet<PersonId>>
        {
            [G] = (groupMembers ?? [Jeff, Amanda]).ToHashSet(),
            [PJ] = new HashSet<PersonId> { Jeff },
        },
        [new TagRule("employer", new HashSet<PersonId> { Jeff })]);

    private static Visibility V(Scope s, string[]? tags = null, PersonId[]? sharedWith = null, bool guestVisible = false) =>
        new(s, (tags ?? []).ToHashSet(), (sharedWith ?? []).ToHashSet(), guestVisible);

    private static bool See(PersonId p, Visibility v, CircleSnapshot? c = null) =>
        VisibilityPolicy.CanSee(p, v, c ?? Snapshot());

    [Fact]
    public void person_scope_visible_only_to_owner()
    {
        var v = Visibility.Of(Scope.Person(Jeff));
        See(Jeff, v).ShouldBeTrue();
        See(Amanda, v).ShouldBeFalse();
    }

    [Fact]
    public void person_scope_shared_with()
    {
        var v = V(Scope.Person(Jeff), sharedWith: [Amanda]);
        See(Amanda, v).ShouldBeTrue();
        See(Gus, v).ShouldBeFalse();
    }

    [Fact]
    public void room_scope_follows_current_members()
    {
        var v = Visibility.Of(Scope.Room(G));
        See(Jeff, v).ShouldBeTrue();
        See(Amanda, v).ShouldBeTrue();
        See(Gus, v).ShouldBeFalse();

        var afterRemoval = Snapshot(groupMembers: [Jeff]);
        See(Amanda, v, afterRemoval).ShouldBeFalse();
    }

    [Fact]
    public void room_scope_shared_with_non_member()
    {
        var v = V(Scope.Room(PJ), sharedWith: [Amanda]);
        See(Amanda, v).ShouldBeTrue();
        See(Gus, v).ShouldBeFalse();
    }

    [Fact]
    public void circle_scope_hides_from_guests_unless_marked()
    {
        See(Gus, Visibility.Of(Scope.Circle(C))).ShouldBeFalse();
        See(Amanda, Visibility.Of(Scope.Circle(C))).ShouldBeTrue();
        See(Gus, V(Scope.Circle(C), guestVisible: true)).ShouldBeTrue();
    }

    [Fact]
    public void circle_scope_of_other_circle_is_invisible()
    {
        See(Jeff, Visibility.Of(Scope.Circle(new CircleId(Guid.NewGuid())))).ShouldBeFalse();
    }

    [Fact]
    public void employer_tag_narrows_every_scope()
    {
        Visibility[] tagged =
        [
            V(Scope.Room(G), tags: ["employer"]),
            V(Scope.Circle(C), tags: ["employer"]),
            V(Scope.Person(Jeff), tags: ["employer"], sharedWith: [Amanda]),
        ];

        foreach (var v in tagged)
        {
            See(Amanda, v).ShouldBeFalse(v.Scope.ToString());
            See(Jeff, v).ShouldBeTrue(v.Scope.ToString());
        }
    }

    [Fact]
    public void tag_match_is_case_insensitive()
    {
        See(Amanda, V(Scope.Room(G), tags: ["Employer"])).ShouldBeFalse();
    }

    [Fact]
    public void tag_without_rule_does_not_narrow()
    {
        See(Amanda, V(Scope.Room(G), tags: ["recipes"])).ShouldBeTrue();
    }

    [Fact]
    public void agent_scope_invisible_to_people()
    {
        See(Jeff, Visibility.Of(Scope.Agent(new AgentId("jules")))).ShouldBeFalse();
        See(Jeff, V(Scope.Agent(new AgentId("jules")), sharedWith: [Jeff])).ShouldBeTrue();
    }

    [Fact]
    public void usable_for_requires_whole_audience()
    {
        var v = Visibility.Of(Scope.Person(Jeff));
        VisibilityPolicy.UsableFor(new HashSet<PersonId> { Jeff }, v, Snapshot()).ShouldBeTrue();
        VisibilityPolicy.UsableFor(new HashSet<PersonId> { Jeff, Amanda }, v, Snapshot()).ShouldBeFalse();
        VisibilityPolicy.UsableFor(new HashSet<PersonId> { Amanda, Jeff }, v, Snapshot()).ShouldBeFalse();
    }

    [Fact]
    public void empty_audience_sees_nothing()
    {
        VisibilityPolicy.UsableFor(new HashSet<PersonId>(), Visibility.Of(Scope.Circle(C)), Snapshot()).ShouldBeFalse();
    }

    [Fact]
    public void unknown_person_sees_nothing()
    {
        var stranger = new PersonId(Guid.NewGuid());
        See(stranger, Visibility.Of(Scope.Circle(C))).ShouldBeFalse();
        See(stranger, V(Scope.Circle(C), guestVisible: true)).ShouldBeFalse();
        See(stranger, V(Scope.Person(Jeff), sharedWith: [stranger])).ShouldBeFalse();
        See(stranger, Visibility.Of(Scope.Person(stranger))).ShouldBeFalse();
        VisibilityPolicy.UsableFor(new HashSet<PersonId> { Jeff, stranger }, Visibility.Of(Scope.Circle(C)), Snapshot()).ShouldBeFalse();
    }

    [Fact]
    public void unknown_room_is_invisible()
    {
        See(Jeff, Visibility.Of(Scope.Room(new RoomId(Guid.NewGuid())))).ShouldBeFalse();
    }
}
