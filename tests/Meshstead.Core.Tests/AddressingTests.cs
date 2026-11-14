using Meshstead.Addressing;
using Meshstead.Rooms;
using A = Meshstead.Addressing.Addressing;

namespace Meshstead.Core.Tests;

public class AddressingTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 10, 18, 0, 0, TimeSpan.Zero);
    private static readonly EngagementSettings Settings = new();
    private static readonly RoomAgent Carlos = new("carlos", "Carlos");
    private static readonly RoomAgent Sage = new("sage", "Sage");

    private static AddressingDecision InSharedRoom(string text, IReadOnlyDictionary<string, Engagement>? engaged = null,
        string[]? people = null, RoomAgent[]? agents = null) =>
        A.Decide(text, RoomKind.Shared, agents ?? [Carlos], people ?? [], engaged ?? new Dictionary<string, Engagement>(), Now, Settings);

    private static Dictionary<string, Engagement> EngagedCarlos(TimeSpan? ago = null, int since = 0) => new()
    {
        ["carlos"] = new Engagement { EngagedAt = Now - (ago ?? TimeSpan.FromMinutes(1)), LastActivity = Now - (ago ?? TimeSpan.FromMinutes(1)), PeopleMessagesSince = since },
    };

    [Fact]
    public void private_room_always_answers()
    {
        var d = A.Decide("hi", RoomKind.Private, [Carlos], [], new Dictionary<string, Engagement>(), Now, Settings);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]);
        d.Engage.ShouldBeEmpty();
        d.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void shared_room_message_naming_nobody_is_silent()
    {
        var d = InSharedRoom("anyone seen my keys?");
        d.Turns.ShouldBeEmpty();
        d.Engage.ShouldBeEmpty();
    }

    [Fact]
    public void at_mention_requires_an_answer_and_engages()
    {
        var d = InSharedRoom("what time is pickup @carlos");
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]);
        d.Engage.ShouldBe(["carlos"]);
    }

    [Fact]
    public void bare_name_is_optional_and_engages()
    {
        var d = InSharedRoom("Carlos said it's at 3", people: ["Amanda"]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, true)]);
        d.Engage.ShouldBe(["carlos"]);
    }

    [Theory]
    [InlineData("CARLOS!", true)]
    [InlineData("ok carlos, thoughts", true)]
    [InlineData("Carlos's idea", true)]
    [InlineData("Carloss", false)]
    [InlineData("carlosito", false)]
    public void display_name_matches_whole_words_only(string text, bool addressed) =>
        InSharedRoom(text).Turns.Any(t => t.Agent == "carlos").ShouldBe(addressed);

    [Theory]
    [InlineData("mail jeff@carlos.com")]
    [InlineData("see x.io/@carlos")]
    [InlineData("@carlosito hi")]
    public void at_mention_inside_a_word_or_address_does_not_count(string text) =>
        InSharedRoom(text).Turns.ShouldBeEmpty();

    [Fact]
    public void bare_name_shared_with_a_person_does_not_address_the_agent()
    {
        InSharedRoom("Carlos is late", people: ["Carlos"]).Turns.ShouldBeEmpty();
        InSharedRoom("@carlos is Carlos late?", people: ["Carlos"]).Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]);
    }

    [Fact]
    public void engaged_agent_gets_optional_turn_for_unnamed_message()
    {
        var d = InSharedRoom("how about 4?", EngagedCarlos(), people: ["Amanda"]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false)]);
        d.Engage.ShouldBeEmpty();
        d.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void engaged_agent_stays_out_when_someone_else_is_named()
    {
        var d = InSharedRoom("Amanda, can you?", EngagedCarlos(), people: ["Amanda"]);
        d.Turns.ShouldBeEmpty();
        d.Ended.ShouldBeEmpty();

        InSharedRoom("@sage what do you think", EngagedCarlos(), agents: [Carlos, Sage]).Turns.ShouldBe([new PlannedTurn("sage", TurnMode.Required, false)]);
    }

    [Fact]
    public void engaged_agent_stays_out_when_another_agent_is_named_plainly()
    {
        // Carlos is engaged, and the message names Sage by bare name: Carlos does not also get a listening turn.
        var d = InSharedRoom("Sage, what do you think", EngagedCarlos(), people: ["Amanda"], agents: [Carlos, Sage]);

        d.Turns.ShouldBe([new PlannedTurn("sage", TurnMode.Optional, true)]);
    }

    [Fact]
    public void alone_with_two_agents_a_plainly_named_one_must_answer_and_the_listener_stays_out()
    {
        // No other people: the single due turn can only be for the one named, so it is promoted to Required.
        var d = InSharedRoom("Sage, what do you think", EngagedCarlos(), agents: [Carlos, Sage]);

        d.Turns.ShouldBe([new PlannedTurn("sage", TurnMode.Required, true)]);
    }

    [Fact]
    public void idle_engagement_ends_dated_at_expiry()
    {
        var engaged = EngagedCarlos(TimeSpan.FromMinutes(61));
        var last = engaged["carlos"].LastActivity;

        var quiet = InSharedRoom("how about 4?", engaged);
        quiet.Ended.ShouldBe([new Ending("carlos", DisengageReason.Idle, last + TimeSpan.FromMinutes(60))]);
        quiet.Turns.ShouldBeEmpty();

        var named = InSharedRoom("carlos, 4?", engaged, people: ["Amanda"]);
        named.Ended.ShouldBe([new Ending("carlos", DisengageReason.Idle, last + TimeSpan.FromMinutes(60))]);
        named.Engage.ShouldBe(["carlos"]);
        named.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, true)]);
    }

    [Fact]
    public void drift_ends_engagement_after_fifteen_unnamed_messages()
    {
        var drifted = InSharedRoom("lol", EngagedCarlos(since: 15));
        drifted.Ended.ShouldBe([new Ending("carlos", DisengageReason.Drift, Now)]);
        drifted.Turns.ShouldBeEmpty();

        var still = InSharedRoom("lol", EngagedCarlos(since: 14), people: ["Amanda"]);
        still.Ended.ShouldBeEmpty();
        still.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false)]);

        InSharedRoom("carlos?", EngagedCarlos(since: 15)).Ended.ShouldBeEmpty(); // naming him keeps him
    }

    [Fact]
    public void two_agents_named_required_first()
    {
        var d = InSharedRoom("Carlos, ask @sage", agents: [Carlos, Sage]);
        d.Turns.ShouldBe([new PlannedTurn("sage", TurnMode.Required, false), new PlannedTurn("carlos", TurnMode.Optional, true)]);
        d.Engage.ShouldBe(["carlos", "sage"], ignoreOrder: true);
    }

    [Fact]
    public void agent_not_in_room_is_never_addressed()
    {
        InSharedRoom("@carlos hi", agents: [Sage]).Turns.ShouldBeEmpty();
        InSharedRoom("hi", EngagedCarlos(), agents: [Sage]).Turns.ShouldBeEmpty(); // a stale engagement for an absent agent is ignored
    }

    [Fact]
    public void one_person_room_with_one_listening_agent_must_answer_an_unaddressed_message()
    {
        // Nobody else is here to be talked to, so a message that names nobody can only be for the agent.
        var d = InSharedRoom("Are you listening?", EngagedCarlos(), people: []);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]);
        d.Engage.ShouldBeEmpty();
    }

    [Fact]
    public void one_person_room_bare_name_turn_is_required_too()
    {
        InSharedRoom("Carlos said it's at 3", people: []).Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, true)]);
    }

    [Fact]
    public void room_with_two_people_keeps_the_listening_turn_optional()
    {
        InSharedRoom("Are you listening?", EngagedCarlos(), people: ["Amanda"]).Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false)]);
    }

    [Fact]
    public void one_person_but_two_agents_due_a_turn_stays_optional()
    {
        var both = new Dictionary<string, Engagement>(EngagedCarlos()) { ["sage"] = EngagedCarlos()["carlos"] };
        InSharedRoom("Are you listening?", both, people: [], agents: [Carlos, Sage]).Turns.ShouldBe(
            [new PlannedTurn("carlos", TurnMode.Optional, false), new PlannedTurn("sage", TurnMode.Optional, false)]);
    }

    [Fact]
    public void one_person_with_two_agents_but_only_one_due_a_turn_is_required()
    {
        // Sage is in the room but not listening and not named: only Carlos gets a turn.
        InSharedRoom("Are you listening?", EngagedCarlos(), people: [], agents: [Carlos, Sage]).Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]);
    }
}

public class ConversationThreadTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 10, 18, 0, 0, TimeSpan.Zero);

    private static MessagePosted Post(AuthorKind kind, string author, DateTimeOffset at) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), kind, author, "x", "room:x", [], [], false, at, null);

    [Fact]
    public void engagement_counts_people_and_resets_on_agent_post()
    {
        var t = new ConversationThread();
        t.Apply(new AgentEngaged("carlos", Guid.NewGuid(), Guid.NewGuid(), T0));
        t.Engaged["carlos"].LastActivity.ShouldBe(T0);

        t.Apply(Post(AuthorKind.Person, Guid.NewGuid().ToString(), T0.AddMinutes(1)));
        t.Apply(Post(AuthorKind.Person, Guid.NewGuid().ToString(), T0.AddMinutes(2)));
        t.Engaged["carlos"].PeopleMessagesSince.ShouldBe(2);

        t.Apply(Post(AuthorKind.Agent, "sage", T0.AddMinutes(3))); // another agent doesn't reset carlos
        t.Engaged["carlos"].PeopleMessagesSince.ShouldBe(2);

        t.Apply(Post(AuthorKind.Agent, "carlos", T0.AddMinutes(4)));
        t.Engaged["carlos"].PeopleMessagesSince.ShouldBe(0);
        t.Engaged["carlos"].LastActivity.ShouldBe(T0.AddMinutes(4));

        var turn = Guid.NewGuid();
        t.Apply(new TurnQueued(turn, "carlos", Guid.Parse("00000000-0000-0000-0000-000000000001"), TurnMode.Optional));
        t.LastQueued["carlos"].ShouldBe(Guid.Parse("00000000-0000-0000-0000-000000000001"));

        t.Apply(new TurnStarted(turn, Guid.NewGuid(), "carlos", Guid.NewGuid(), TurnMode.Optional));
        t.Apply(new TurnPassed(turn));
        t.ActiveTurn.ShouldBeNull();

        t.Apply(new AgentDisengaged("carlos", DisengageReason.Dismissed, Guid.NewGuid(), T0.AddMinutes(5)));
        t.Engaged.ShouldNotContainKey("carlos");
    }
}
