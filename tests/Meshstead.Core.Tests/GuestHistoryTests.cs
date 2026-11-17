using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests;

/// <summary>Unit layer of the guest-history rule (spec §3.6): what a guest of a shared room may read, by time and by turn.</summary>
public class GuestHistoryTests
{
    private static readonly PersonId Admin = new(Guid.NewGuid());
    private static readonly PersonId Member = new(Guid.NewGuid());
    private static readonly PersonId Guest = new(Guid.NewGuid());
    private static readonly PersonId OtherGuest = new(Guid.NewGuid());
    private static readonly PersonId NoTimeGuest = new(Guid.NewGuid());
    private static readonly PersonId Stranger = new(Guid.NewGuid());
    private static readonly OrgId C = new(Guid.NewGuid());
    private static readonly RoomId G = new(Guid.NewGuid());
    private static readonly RoomId Other = new(Guid.NewGuid());
    private static readonly RoomId Private = new(Guid.NewGuid());

    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset GuestJoined = T0.AddHours(2);
    private static readonly DateTimeOffset OtherGuestJoined = T0.AddHours(5);
    private static readonly DateTimeOffset GuestJoinedOther = T0.AddHours(8);

    private static OrgSnapshot Snapshot(bool withJoins = true) => new(
        C,
        new Dictionary<PersonId, OrgRole>
        {
            [Admin] = OrgRole.Admin,
            [Member] = OrgRole.Member,
            [Guest] = OrgRole.Guest,
            [OtherGuest] = OrgRole.Guest,
            [NoTimeGuest] = OrgRole.Guest,
        },
        new Dictionary<RoomId, IReadOnlySet<PersonId>>
        {
            [G] = new HashSet<PersonId> { Admin, Member, Guest, OtherGuest, NoTimeGuest },
            [Other] = new HashSet<PersonId> { Admin, Member, Guest },
            [Private] = new HashSet<PersonId> { Guest },
        },
        [],
        GuestJoins: withJoins
            ? new Dictionary<RoomId, IReadOnlyDictionary<PersonId, DateTimeOffset?>>
            {
                [G] = new Dictionary<PersonId, DateTimeOffset?>
                {
                    [Guest] = GuestJoined, [OtherGuest] = OtherGuestJoined, [NoTimeGuest] = null,
                },
                [Other] = new Dictionary<PersonId, DateTimeOffset?> { [Guest] = GuestJoinedOther },
            }
            : null);

    private static TurnWitness Turn(IEnumerable<PersonId> audience, DateTimeOffset? from) =>
        new(audience.Select(p => p.Value).ToList(), from);

    [Fact]
    public void a_member_is_never_held_back()
    {
        var org = Snapshot();
        var longBefore = T0.AddYears(-1);
        foreach (var viewer in new[] { Member, Admin })
        {
            GuestHistory.MayRead(viewer, G, longBefore, null, org).ShouldBeTrue();
            // A turn the member was not in, and one nothing is known about: members are not held back by a join time.
            GuestHistory.MayRead(viewer, G, longBefore, Turn([], T0), org).ShouldBeTrue();
            GuestHistory.MayRead(viewer, G, longBefore, TurnWitness.Unknown, org).ShouldBeTrue();
        }
    }

    [Fact]
    public void a_guest_reads_a_persons_message_from_their_join_time_on()
    {
        var org = Snapshot();
        GuestHistory.MayRead(Guest, G, GuestJoined - TimeSpan.FromTicks(1), null, org).ShouldBeFalse();
        GuestHistory.MayRead(Guest, G, GuestJoined, null, org).ShouldBeTrue();
        GuestHistory.MayRead(Guest, G, GuestJoined.AddMinutes(1), null, org).ShouldBeTrue();
    }

    [Fact]
    public void a_guest_reads_nothing_when_their_join_time_is_missing()
    {
        var org = Snapshot();
        GuestHistory.MayRead(NoTimeGuest, G, DateTimeOffset.MaxValue - TimeSpan.FromDays(1), null, org).ShouldBeFalse();
        GuestHistory.MayRead(NoTimeGuest, G, T0, null, org).ShouldBeFalse();
        // Control: a guest with a time, and a member, read the same moment.
        GuestHistory.MayRead(Guest, G, T0.AddDays(30), null, org).ShouldBeTrue();
        GuestHistory.MayRead(Member, G, T0, null, org).ShouldBeTrue();
    }

    [Fact]
    public void a_guest_reads_a_turns_work_only_if_they_were_in_its_audience()
    {
        var org = Snapshot();
        var at = GuestJoined.AddHours(1);
        var start = GuestJoined.AddMinutes(30);
        GuestHistory.MayRead(Guest, G, at, Turn([Member, OtherGuest], start), org).ShouldBeFalse();
        // Control: the same turn with the guest in its audience.
        GuestHistory.MayRead(Guest, G, at, Turn([Member, Guest], start), org).ShouldBeTrue();
    }

    [Fact]
    public void a_guest_who_came_back_after_a_turn_started_does_not_read_its_work()
    {
        var org = Snapshot();
        var at = GuestJoined.AddHours(3);
        // The guest's current join is after the turn began: they were away while it worked.
        GuestHistory.MayRead(Guest, G, at, Turn([Guest], GuestJoined - TimeSpan.FromTicks(1)), org).ShouldBeFalse();
        // Control: the turn started at the very moment of the join, or after it.
        GuestHistory.MayRead(Guest, G, at, Turn([Guest], GuestJoined), org).ShouldBeTrue();
        GuestHistory.MayRead(Guest, G, at, Turn([Guest], GuestJoined.AddTicks(1)), org).ShouldBeTrue();
    }

    [Fact]
    public void an_unknown_turn_is_read_by_no_guest()
    {
        var org = Snapshot();
        GuestHistory.MayRead(Guest, G, T0.AddDays(30), TurnWitness.Unknown, org).ShouldBeFalse();
        // A turn with an audience but no start, and one with a start but no audience, are as unknown.
        GuestHistory.MayRead(Guest, G, T0.AddDays(30), Turn([Guest], null), org).ShouldBeFalse();
        GuestHistory.MayRead(Guest, G, T0.AddDays(30), new TurnWitness(null, GuestJoined), org).ShouldBeFalse();
        GuestHistory.MayRead(Member, G, T0.AddDays(30), TurnWitness.Unknown, org).ShouldBeTrue();
    }

    [Fact]
    public void a_guests_private_room_is_theirs()
    {
        var org = Snapshot();
        GuestHistory.Since(org, Private, Guest).ShouldBeNull();
        GuestHistory.MayRead(Guest, Private, T0.AddYears(-1), null, org).ShouldBeTrue();
        GuestHistory.AnyGuest(new HashSet<PersonId> { Guest }, Private, org).ShouldBeFalse();
    }

    [Fact]
    public void join_times_are_per_room()
    {
        var org = Snapshot();
        // Joined room G early and room Other late: a message from between the two reads in G and not in Other.
        var between = GuestJoined.AddHours(1);
        GuestHistory.MayRead(Guest, G, between, null, org).ShouldBeTrue();
        GuestHistory.MayRead(Guest, Other, between, null, org).ShouldBeFalse();
        GuestHistory.Since(org, Other, Guest).ShouldBe(GuestJoinedOther);
    }

    [Fact]
    public void a_guest_of_the_org_who_is_not_listed_in_the_room_reads_nothing()
    {
        var org = Snapshot();
        // OtherGuest is in the org with the Guest role but is not listed in room Other.
        GuestHistory.Since(org, Other, OtherGuest).ShouldBe(DateTimeOffset.MaxValue);
        GuestHistory.MayRead(OtherGuest, Other, T0.AddDays(30), null, org).ShouldBeFalse();
        // Control: a guest who is listed in that room reads from their join.
        GuestHistory.MayRead(Guest, Other, GuestJoinedOther.AddDays(30), null, org).ShouldBeTrue();
    }

    [Fact]
    public void a_room_the_org_does_not_know_holds_a_guest_back()
    {
        var org = Snapshot();
        // A room being deleted, another org's room and an id that is no room are all absent from the snapshot: only a private
        // room the snapshot knows is the guest's own.
        var unknown = new RoomId(Guid.NewGuid());
        GuestHistory.Since(org, unknown, Guest).ShouldBe(DateTimeOffset.MaxValue);
        GuestHistory.MayRead(Guest, unknown, DateTimeOffset.UnixEpoch, null, org).ShouldBeFalse();
        GuestHistory.AnyGuest(new HashSet<PersonId> { Guest }, unknown, org).ShouldBeTrue();
        // Controls: the guest's private room, and a member in the unknown room (today's checks decide for a member).
        GuestHistory.MayRead(Guest, Private, DateTimeOffset.UnixEpoch, null, org).ShouldBeTrue();
        GuestHistory.MayRead(Member, unknown, DateTimeOffset.UnixEpoch, null, org).ShouldBeTrue();
    }

    [Fact]
    public void a_snapshot_without_join_times_reads_every_guest_as_new()
    {
        var org = Snapshot(withJoins: false);
        GuestHistory.MayRead(Guest, G, T0.AddDays(30), null, org).ShouldBeFalse();
        GuestHistory.MayRead(Guest, Private, T0.AddDays(30), null, org).ShouldBeFalse();
        GuestHistory.MayRead(Member, G, T0, null, org).ShouldBeTrue();
        GuestHistory.Since(org, G, Guest).ShouldBe(DateTimeOffset.MaxValue);
    }

    [Fact]
    public void someone_the_org_does_not_know_counts_as_a_guest()
    {
        var org = Snapshot();
        GuestHistory.AnyGuest(new HashSet<PersonId> { Stranger }, G, org).ShouldBeTrue();
        GuestHistory.MayRead(Stranger, G, T0.AddDays(30), null, org).ShouldBeFalse();
        GuestHistory.AnyGuest(new HashSet<PersonId> { Member }, G, org).ShouldBeFalse();
        GuestHistory.AnyGuest(new HashSet<PersonId> { Member, Admin }, G, org).ShouldBeFalse();
        GuestHistory.AnyGuest(new HashSet<PersonId> { Member, Guest }, G, org).ShouldBeTrue();
    }

    [Fact]
    public void a_guest_hears_a_turn_only_for_a_message_from_after_their_join()
    {
        var org = Snapshot();
        GuestHistory.Hears(Guest, G, GuestJoined - TimeSpan.FromTicks(1), org).ShouldBeFalse();
        GuestHistory.Hears(Guest, G, GuestJoined, org).ShouldBeTrue();
        GuestHistory.Hears(NoTimeGuest, G, T0.AddDays(30), org).ShouldBeFalse();
        // Control: a member hears a turn for a message from before anyone's join.
        GuestHistory.Hears(Member, G, T0.AddYears(-1), org).ShouldBeTrue();
    }

    [Fact]
    public void latest_since_is_the_latest_join_of_the_guests()
    {
        var org = Snapshot();
        GuestHistory.LatestSince(new HashSet<PersonId> { Member, Guest, OtherGuest }, G, org).ShouldBe(OtherGuestJoined);
        GuestHistory.LatestSince(new HashSet<PersonId> { Guest }, G, org).ShouldBe(GuestJoined);
        GuestHistory.LatestSince(new HashSet<PersonId> { Member, Admin }, G, org).ShouldBeNull();
        // A guest with no time makes the latest "nothing at all".
        GuestHistory.LatestSince(new HashSet<PersonId> { Guest, NoTimeGuest }, G, org).ShouldBe(DateTimeOffset.MaxValue);
    }

    [Fact]
    public void every_person_in_an_audience_must_be_allowed_to_read()
    {
        var org = Snapshot();
        var at = OtherGuestJoined.AddMinutes(1);
        GuestHistory.MayAllRead(new HashSet<PersonId> { Member, Guest, OtherGuest }, G, at, null, org).ShouldBeTrue();
        // The second guest joined after this message, so one person in the audience may not read it.
        GuestHistory.MayAllRead(new HashSet<PersonId> { Member, Guest, OtherGuest }, G, OtherGuestJoined - TimeSpan.FromTicks(1), null, org).ShouldBeFalse();
        GuestHistory.MayAllRead(new HashSet<PersonId> { Member, Admin }, G, T0, null, org).ShouldBeTrue();
    }

    [Fact]
    public void a_persons_and_a_jobs_message_has_no_witness_and_an_agents_is_its_turns()
    {
        var turn = Guid.NewGuid();
        var witness = new TurnWitness([Guest.Value], GuestJoined);
        var turns = new Dictionary<Guid, TurnWitness> { [turn] = witness };

        TurnWitnesses.For(Message(AuthorKind.Person, turn), turns).ShouldBeNull();
        TurnWitnesses.For(Message(AuthorKind.Job, turn), turns).ShouldBeNull();
        TurnWitnesses.For(Message(AuthorKind.Agent, turn), turns).ShouldBeSameAs(witness);
    }

    [Fact]
    public void an_agents_message_with_no_turn_or_no_turn_record_is_unknown()
    {
        var turns = new Dictionary<Guid, TurnWitness>();
        TurnWitnesses.For(Message(AuthorKind.Agent, null), turns).ShouldBeSameAs(TurnWitness.Unknown);
        TurnWitnesses.For(Message(AuthorKind.Agent, Guid.NewGuid()), turns).ShouldBeSameAs(TurnWitness.Unknown);
    }

    [Fact]
    public void a_kind_of_author_nobody_has_decided_on_is_unknown()
    {
        var turn = Guid.NewGuid();
        var turns = new Dictionary<Guid, TurnWitness> { [turn] = new([Guest.Value], GuestJoined) };
        TurnWitnesses.For(Message((AuthorKind)99, turn), turns).ShouldBeSameAs(TurnWitness.Unknown);
    }

    private static MessageRecord Message(AuthorKind kind, Guid? turn) =>
        new() { Id = Guid.NewGuid(), AuthorKind = kind, TurnId = turn, At = T0 };
}
