using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests;

/// <summary>
/// Who may approve or deny an approval card (Jeff, 2026-11-10): authority follows what the action acts on.
/// One row of the table per test. G = {Jeff (admin), Amanda, Sam}; H = {Jeff, Amanda}; K = {Amanda, Sam, Dee (admin)};
/// Gus is a guest in G.
/// </summary>
public class ApprovalAuthorityTests
{
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly PersonId Sam = new(Guid.NewGuid());
    private static readonly PersonId Dee = new(Guid.NewGuid());
    private static readonly PersonId Gus = new(Guid.NewGuid());
    private static readonly OrgId C = new(Guid.NewGuid());
    private static readonly RoomId G = new(Guid.NewGuid());
    private static readonly RoomId H = new(Guid.NewGuid());
    private static readonly RoomId K = new(Guid.NewGuid());

    private static OrgSnapshot Org(IEnumerable<PersonId>? inG = null, params TagRule[] rules) => new(
        C,
        new Dictionary<PersonId, OrgRole>
        {
            [Jeff] = OrgRole.Admin,
            [Amanda] = OrgRole.Member,
            [Sam] = OrgRole.Member,
            [Dee] = OrgRole.Admin,
            [Gus] = OrgRole.Guest,
        },
        new Dictionary<RoomId, IReadOnlySet<PersonId>>
        {
            [G] = (inG ?? [Jeff, Amanda, Sam, Gus]).ToHashSet(),
            [H] = new HashSet<PersonId> { Jeff, Amanda },
            [K] = new HashSet<PersonId> { Amanda, Sam, Dee },
        },
        rules);

    /// <summary>A card asked for by <paramref name="owner"/> in a thread of G, seen by everyone in G when it was made.</summary>
    private static PendingApproval Card(PersonId owner, string target, string[]? tags = null, bool builtWithGuest = false, PersonId[]? audience = null,
        string? turnKey = null, string? standingKey = null) => new()
    {
        TurnId = Guid.NewGuid(),
        Step = 1,
        CallId = "c1",
        Agent = "jules",
        Tool = "a_tool",
        ArgumentsJson = "{}",
        Owner = owner.Value,
        Target = target,
        Audience = [.. (audience ?? [Jeff, Amanda, Sam, Gus]).Select(p => p.Value)],
        SourceTags = [.. tags ?? []],
        BuiltWithGuest = builtWithGuest,
        Reason = "why",
        RequestedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        TurnKey = turnKey,
        StandingKey = standingKey,
    };

    private static string PersonOf(PersonId p) => Scope.Person(p).ToString();
    private static string RoomOf(RoomId r) => Scope.Room(r).ToString();
    private static string OrgOf() => Scope.Org(C).ToString();

    private static (bool Approve, bool Deny) For(PersonId viewer, PendingApproval card, OrgSnapshot? org = null, RoomId? threadRoom = null) =>
        ApprovalAuthority.For(viewer, card, threadRoom ?? G, org ?? Org());

    [Fact]
    public void the_owner_approves_their_own_things() =>
        For(Amanda, Card(Amanda, PersonOf(Amanda))).ShouldBe((true, true));

    [Fact]
    public void an_admin_may_deny_but_not_approve_a_persons_things() =>
        For(Jeff, Card(Amanda, PersonOf(Amanda))).ShouldBe((false, true));

    [Fact]
    public void another_member_may_do_neither_to_a_persons_things()
    {
        For(Sam, Card(Amanda, PersonOf(Amanda))).ShouldBe((false, false));
        // A person's things are theirs alone: the owner of the card cannot approve acting on someone else's.
        For(Amanda, Card(Amanda, PersonOf(Sam))).Approve.ShouldBeFalse();
        For(Sam, Card(Amanda, PersonOf(Sam))).Approve.ShouldBeFalse();
    }

    [Fact]
    public void the_asker_approves_a_rooms_things()
    {
        For(Amanda, Card(Amanda, RoomOf(G))).ShouldBe((true, true));
        For(Amanda, Card(Amanda, OrgOf())).ShouldBe((true, true));
    }

    [Fact]
    public void an_admin_in_the_room_approves_a_rooms_things()
    {
        For(Jeff, Card(Amanda, RoomOf(G))).ShouldBe((true, true));
        // The org's things: an admin in the thread's room.
        For(Jeff, Card(Amanda, OrgOf())).ShouldBe((true, true));
    }

    [Fact]
    public void an_admin_outside_that_room_may_do_neither()
    {
        // The card is in G (Jeff is there and sees it), but the room it acts on is K, which Jeff is not in.
        For(Jeff, Card(Amanda, RoomOf(K))).ShouldBe((false, false));
        // Dee is an admin in K, which the action acts on, but the card is in G's thread, which she is not in.
        For(Dee, Card(Amanda, RoomOf(K))).ShouldBe((false, false));
        // An org's things are approved by an admin in the thread's room, and Dee is not in it.
        For(Dee, Card(Amanda, OrgOf())).ShouldBe((false, false));
    }

    [Fact]
    public void another_member_may_do_neither_to_a_rooms_things()
    {
        For(Sam, Card(Amanda, RoomOf(G))).ShouldBe((false, false));
        For(Sam, Card(Amanda, OrgOf())).ShouldBe((false, false));
    }

    [Fact]
    public void whoever_cannot_see_the_card_may_do_nothing()
    {
        // Each case for an admin, against a room's things, where the role would otherwise allow both.
        var card = Card(Amanda, RoomOf(G));
        For(Jeff, card).ShouldBe((true, true)); // the baseline the four cases take away

        // Not in the thread's room now.
        var jeffGone = Org(inG: [Amanda, Sam, Gus]);
        ApprovalAuthority.CanSeeCard(Jeff, card, G, jeffGone).ShouldBeFalse();
        For(Jeff, card, jeffGone).ShouldBe((false, false));

        // Not in the audience the card was made for (joined the room afterwards).
        var notAudience = Card(Amanda, RoomOf(G), audience: [Amanda, Sam]);
        ApprovalAuthority.CanSeeCard(Jeff, notAudience, G, Org()).ShouldBeFalse();
        For(Jeff, notAudience).ShouldBe((false, false));

        // Blocked by a tag rule on what the turn read, added after the card was made.
        var tagged = Card(Amanda, RoomOf(G), tags: ["health"]);
        var healthWall = Org(rules: new TagRule("health", new HashSet<PersonId> { Amanda }));
        ApprovalAuthority.CanSeeCard(Jeff, tagged, G, Org()).ShouldBeTrue();
        ApprovalAuthority.CanSeeCard(Jeff, tagged, G, healthWall).ShouldBeFalse();
        For(Jeff, tagged, healthWall).ShouldBe((false, false));
        For(Amanda, tagged, healthWall).ShouldBe((true, true));

        // A guest today, and the card was made while everyone was a member: it may quote org content.
        var guestTarget = Card(Gus, RoomOf(G));
        For(Gus, guestTarget).ShouldBe((false, false));
        ApprovalAuthority.CanSeeCard(Gus, guestTarget, G, Org()).ShouldBeFalse();
        var builtWithGuest = Card(Gus, RoomOf(G), builtWithGuest: true);
        ApprovalAuthority.CanSeeCard(Gus, builtWithGuest, G, Org()).ShouldBeTrue();
        For(Gus, builtWithGuest).ShouldBe((true, true));
        // A member is not held to it.
        ApprovalAuthority.CanSeeCard(Amanda, Card(Amanda, RoomOf(G)), G, Org()).ShouldBeTrue();

        // Someone not in the org at all.
        For(new PersonId(Guid.NewGuid()), card).ShouldBe((false, false));
    }

    [Fact]
    public void a_target_that_cannot_be_placed_is_never_approved()
    {
        string[] unplaceable = ["agent:jules", "nonsense", "", "room:not-a-guid", "person:", $"org:{Guid.NewGuid()}"];
        foreach (var target in unplaceable)
        {
            For(Amanda, Card(Amanda, target)).ShouldBe((false, true), target);
            For(Jeff, Card(Amanda, target)).ShouldBe((false, true), target);
            For(Sam, Card(Amanda, target)).ShouldBe((false, false), target);
        }
    }

    private static bool MayAllowForTurn(PersonId viewer, PendingApproval card, OrgSnapshot? org = null) =>
        ApprovalAuthority.MayAllowForTurn(viewer, card, G, org ?? Org());

    [Fact]
    public void the_asker_may_allow_their_own_card_for_the_turn()
    {
        MayAllowForTurn(Amanda, Card(Amanda, PersonOf(Amanda), turnKey: "composed-urls")).ShouldBeTrue();
        MayAllowForTurn(Amanda, Card(Amanda, RoomOf(G), turnKey: "danger:clean")).ShouldBeTrue();
        MayAllowForTurn(Amanda, Card(Amanda, OrgOf(), turnKey: "destructive:list_clear")).ShouldBeTrue();

        // Only while they may approve it: not someone else's things, nor a card a tag rule now hides from them.
        MayAllowForTurn(Amanda, Card(Amanda, PersonOf(Sam), turnKey: "composed-urls")).ShouldBeFalse();
        var hidden = Card(Amanda, RoomOf(G), tags: ["health"], turnKey: "danger:clean");
        MayAllowForTurn(Amanda, hidden, Org(rules: new TagRule("health", new HashSet<PersonId> { Sam }))).ShouldBeFalse();
        // Nor once they have left the thread's room.
        MayAllowForTurn(Amanda, Card(Amanda, RoomOf(G), turnKey: "danger:clean"), Org(inG: [Jeff, Sam, Gus])).ShouldBeFalse();
    }

    [Fact]
    public void an_admin_approving_for_someone_else_may_not()
    {
        // Jeff, an admin in the room, may approve Amanda's room card once, and only once.
        var card = Card(Amanda, RoomOf(G), turnKey: "danger:clean");
        For(Jeff, card).ShouldBe((true, true));
        MayAllowForTurn(Jeff, card).ShouldBeFalse();
        MayAllowForTurn(Jeff, Card(Amanda, OrgOf(), turnKey: "destructive:list_clear")).ShouldBeFalse();
        // Another member may not either.
        MayAllowForTurn(Sam, card).ShouldBeFalse();
    }

    [Fact]
    public void nobody_may_for_a_card_without_a_turn_key()
    {
        var card = Card(Amanda, RoomOf(G));
        For(Amanda, card).Approve.ShouldBeTrue();
        MayAllowForTurn(Amanda, card).ShouldBeFalse();
        MayAllowForTurn(Jeff, card).ShouldBeFalse();
        MayAllowForTurn(Amanda, Card(Amanda, PersonOf(Amanda))).ShouldBeFalse();
    }

    private static bool MayAlwaysAllow(PersonId viewer, PendingApproval card, OrgSnapshot? org = null) =>
        ApprovalAuthority.MayAlwaysAllow(viewer, card, G, org ?? Org());

    [Fact]
    public void the_asker_may_always_allow_their_own_card()
    {
        MayAlwaysAllow(Amanda, Card(Amanda, PersonOf(Amanda), standingKey: "composed-urls:host:c.example")).ShouldBeTrue();
        MayAlwaysAllow(Amanda, Card(Amanda, RoomOf(H), standingKey: "list:1")).ShouldBeTrue();
        // Not someone else's things, even on their own card.
        MayAlwaysAllow(Amanda, Card(Amanda, PersonOf(Sam), standingKey: "composed-urls:host:c.example")).ShouldBeFalse();
    }

    [Fact]
    public void an_admin_approving_for_someone_else_may_not_always_allow()
    {
        // Jeff, an admin in H, may approve Amanda's card for H's things, and only once.
        var card = Card(Amanda, RoomOf(H), standingKey: "list:1");
        For(Jeff, card).Approve.ShouldBeTrue();
        MayAlwaysAllow(Jeff, card).ShouldBeFalse();
        MayAlwaysAllow(Jeff, Card(Amanda, OrgOf(), standingKey: "list:2")).ShouldBeFalse();
        MayAlwaysAllow(Sam, card).ShouldBeFalse();
    }

    [Fact]
    public void nobody_may_always_allow_a_card_without_a_standing_key()
    {
        // A turn key alone (a destructive tool, a room workspace's danger) offers no "always".
        var card = Card(Amanda, PersonOf(Amanda), turnKey: "destructive:list_clear:one");
        For(Amanda, card).Approve.ShouldBeTrue();
        MayAllowForTurn(Amanda, card).ShouldBeTrue();
        MayAlwaysAllow(Amanda, card).ShouldBeFalse();
        MayAlwaysAllow(Jeff, card).ShouldBeFalse();
    }

    [Fact]
    public void someone_who_cannot_see_the_card_may_not_always_allow()
    {
        // A tag rule made after the card hides what it quotes from its own asker.
        var hidden = Card(Amanda, PersonOf(Amanda), tags: ["work"], standingKey: "composed-urls:host:c.example");
        MayAlwaysAllow(Amanda, hidden).ShouldBeTrue("the control: with no tag rule, she may");
        MayAlwaysAllow(Amanda, hidden, Org(rules: new TagRule("work", new HashSet<PersonId> { Sam }))).ShouldBeFalse();
        // Nor once she has left the thread's room.
        MayAlwaysAllow(Amanda, Card(Amanda, PersonOf(Amanda), standingKey: "composed-urls:host:c.example"), Org(inG: [Jeff, Sam, Gus])).ShouldBeFalse();
    }

    [Fact]
    public void only_an_admin_may_allow_a_destination()
    {
        // Given the org as it is now: two admins, a member and a guest
        PersonId admin = new(Guid.NewGuid()), otherAdmin = new(Guid.NewGuid()), member = new(Guid.NewGuid()), guest = new(Guid.NewGuid());
        var org = new OrgSnapshot(C,
            new Dictionary<PersonId, OrgRole> { [admin] = OrgRole.Admin, [otherAdmin] = OrgRole.Admin, [member] = OrgRole.Member, [guest] = OrgRole.Guest },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>(), []);

        // Then its admins may let Meshstead reach a new address on its network, and nobody else may.
        ApprovalAuthority.MayAllowDestination(admin, org).ShouldBeTrue();
        ApprovalAuthority.MayAllowDestination(otherAdmin, org).ShouldBeTrue();
        ApprovalAuthority.MayAllowDestination(member, org).ShouldBeFalse("a member");
        ApprovalAuthority.MayAllowDestination(guest, org).ShouldBeFalse("a guest");
        ApprovalAuthority.MayAllowDestination(new PersonId(Guid.NewGuid()), org).ShouldBeFalse("someone not in the org");

        // And an admin demoted since is judged by the org as it is now, not as it was.
        var demoted = org with { People = new Dictionary<PersonId, OrgRole>(org.People) { [admin] = OrgRole.Member } };
        ApprovalAuthority.MayAllowDestination(admin, demoted).ShouldBeFalse("demoted to member");
        ApprovalAuthority.MayAllowDestination(otherAdmin, demoted).ShouldBeTrue("the control: another admin still may");
    }
}
