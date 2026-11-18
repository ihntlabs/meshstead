using Meshstead.Orgs;

namespace Meshstead.Core.Tests;

/// <summary>Unit layer of the leak suite: the visibility rule (spec §4).</summary>
public class VisibilityPolicyTests
{
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly PersonId Gus = new(Guid.NewGuid());
    private static readonly OrgId C = new(Guid.NewGuid());
    private static readonly RoomId G = new(Guid.NewGuid());
    private static readonly RoomId PJ = new(Guid.NewGuid());

    private static OrgSnapshot Snapshot(IEnumerable<PersonId>? roomMembers = null) => new(
        C,
        new Dictionary<PersonId, OrgRole>
        {
            [Jeff] = OrgRole.Admin,
            [Amanda] = OrgRole.Member,
            [Gus] = OrgRole.Member,
        },
        new Dictionary<RoomId, IReadOnlySet<PersonId>>
        {
            [G] = (roomMembers ?? [Jeff, Amanda]).ToHashSet(),
            [PJ] = new HashSet<PersonId> { Jeff },
        },
        [new TagRule("work", new HashSet<PersonId> { Jeff })]);

    private static Visibility V(Scope s, string[]? tags = null, PersonId[]? sharedWith = null) =>
        new(s, (tags ?? []).ToHashSet(), (sharedWith ?? []).ToHashSet());

    private static bool See(PersonId p, Visibility v, OrgSnapshot? c = null) =>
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

        var afterRemoval = Snapshot(roomMembers: [Jeff]);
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
    public void an_org_record_is_seen_by_every_person_of_its_org_and_no_one_else()
    {
        var own = Visibility.Of(Scope.Org(C));
        foreach (var person in new[] { Jeff, Amanda, Gus })
            See(person, own).ShouldBeTrue("every person of the org reads its org records, whatever their role");
        See(new PersonId(Guid.NewGuid()), own).ShouldBeFalse("someone the org does not know");

        var anotherOrgs = Visibility.Of(Scope.Org(new OrgId(Guid.NewGuid())));
        foreach (var person in new[] { Jeff, Amanda, Gus })
            See(person, anotherOrgs).ShouldBeFalse("another org's record");
        See(Jeff, Visibility.Of(new Scope(ScopeKind.Org, "not-a-guid"))).ShouldBeFalse("a scope id that cannot be read");
    }

    [Fact]
    public void org_scope_of_other_org_is_invisible()
    {
        See(Jeff, Visibility.Of(Scope.Org(new OrgId(Guid.NewGuid())))).ShouldBeFalse();
    }

    [Fact]
    public void work_tag_narrows_every_scope()
    {
        Visibility[] tagged =
        [
            V(Scope.Room(G), tags: ["work"]),
            V(Scope.Org(C), tags: ["work"]),
            V(Scope.Person(Jeff), tags: ["work"], sharedWith: [Amanda]),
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
        See(Amanda, V(Scope.Room(G), tags: ["Work"])).ShouldBeFalse();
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
        VisibilityPolicy.UsableFor(new HashSet<PersonId>(), Visibility.Of(Scope.Org(C)), Snapshot()).ShouldBeFalse();
    }

    [Fact]
    public void unknown_person_sees_nothing()
    {
        var stranger = new PersonId(Guid.NewGuid());
        See(stranger, Visibility.Of(Scope.Org(C))).ShouldBeFalse();
        See(stranger, V(Scope.Person(Jeff), sharedWith: [stranger])).ShouldBeFalse();
        See(stranger, Visibility.Of(Scope.Person(stranger))).ShouldBeFalse();
        VisibilityPolicy.UsableFor(new HashSet<PersonId> { Jeff, stranger }, Visibility.Of(Scope.Org(C)), Snapshot()).ShouldBeFalse();
    }

    [Fact]
    public void unknown_room_is_invisible()
    {
        See(Jeff, Visibility.Of(Scope.Room(new RoomId(Guid.NewGuid())))).ShouldBeFalse();
    }
}
