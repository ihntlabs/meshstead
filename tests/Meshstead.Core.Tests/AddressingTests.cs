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
        string[]? people = null, RoomAgent[]? agents = null, string[]? dismissed = null) =>
        A.Decide(text, RoomKind.Shared, agents ?? [Carlos], people ?? [], engaged ?? new Dictionary<string, Engagement>(), Now, Settings, dismissed);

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
    public void shared_room_message_naming_nobody_is_silent_while_another_person_is_there()
    {
        var d = InSharedRoom("anyone seen my keys?", people: ["Amanda"]);
        d.Turns.ShouldBeEmpty();
        d.Engage.ShouldBeEmpty();
        d.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void alone_in_a_shared_room_with_one_agent_an_untagged_message_must_be_answered()
    {
        var d = InSharedRoom("anyone seen my keys?");
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]);
        d.Engage.ShouldBe(["carlos"]);
        d.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void alone_with_two_agents_an_untagged_message_gives_each_an_optional_turn_in_id_order()
    {
        // Given sage first, so the order proves it comes from the ids and not from the room's list.
        var d = InSharedRoom("Hey guys.", agents: [Sage, Carlos]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false), new PlannedTurn("sage", TurnMode.Optional, false)]);
        d.Engage.ShouldBe(["carlos", "sage"], "each starts listening, in id order");
        d.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void alone_with_an_engaged_listener_every_agent_has_exactly_one_turn()
    {
        // Carlos is listening (so already due a turn) and Sage is not: neither is planned twice.
        var d = InSharedRoom("Are you listening?", EngagedCarlos(), agents: [Sage, Carlos]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false), new PlannedTurn("sage", TurnMode.Optional, false)]);
        d.Engage.ShouldBe(["sage"], "Carlos is already listening: engaging him again would reset his clocks");
        d.Ended.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(61, 0, DisengageReason.Idle)]
    [InlineData(1, 15, DisengageReason.Drift)]
    public void alone_an_agent_whose_listening_ended_on_this_message_is_engaged_again(int minutesAgo, int since, DisengageReason reason)
    {
        var engaged = EngagedCarlos(TimeSpan.FromMinutes(minutesAgo), since);
        var d = InSharedRoom("Hey guys.", engaged, agents: [Carlos, Sage]);
        d.Ended.ShouldHaveSingleItem().Reason.ShouldBe(reason);
        d.Ended[0].Agent.ShouldBe("carlos");
        d.Engage.ShouldBe(["carlos", "sage"]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false), new PlannedTurn("sage", TurnMode.Optional, false)]);
    }

    [Fact]
    public void alone_with_no_agents_an_untagged_message_plans_nothing()
    {
        var d = InSharedRoom("Hey guys.", agents: []);
        d.Turns.ShouldBeEmpty();
        d.Engage.ShouldBeEmpty();
        d.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void two_people_and_two_agents_an_untagged_message_is_still_silent_when_nobody_is_engaged()
    {
        var d = InSharedRoom("Hey guys.", people: ["Amanda"], agents: [Carlos, Sage]);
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
        InSharedRoom(text, people: ["Amanda"]).Turns.Any(t => t.Agent == "carlos").ShouldBe(addressed);

    [Theory]
    [InlineData("mail jeff@carlos.com")]
    [InlineData("see x.io/@carlos")]
    [InlineData("@carlosito hi")]
    public void at_mention_inside_a_word_or_address_does_not_count(string text) =>
        InSharedRoom(text, people: ["Amanda"]).Turns.ShouldBeEmpty();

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
        d.Engage.ShouldBe(["sage"], "naming someone engages only who is named, as before");
    }

    [Fact]
    public void idle_engagement_ends_dated_at_expiry()
    {
        var engaged = EngagedCarlos(TimeSpan.FromMinutes(61));
        var last = engaged["carlos"].LastActivity;

        var quiet = InSharedRoom("how about 4?", engaged, people: ["Amanda"]);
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
        var drifted = InSharedRoom("lol", EngagedCarlos(since: 15), people: ["Amanda"]);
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
        InSharedRoom("@carlos hi", people: ["Amanda"], agents: [Sage]).Turns.ShouldBeEmpty();
        InSharedRoom("hi", EngagedCarlos(), people: ["Amanda"], agents: [Sage]).Turns.ShouldBeEmpty(); // a stale engagement for an absent agent is ignored
        // Alone, the agent who is in the room is addressed by an untagged message; the absent one still isn't.
        var alone = InSharedRoom("hi", EngagedCarlos(), agents: [Sage]);
        alone.Turns.ShouldBe([new PlannedTurn("sage", TurnMode.Required, false)]);
        alone.Engage.ShouldBe(["sage"]);
    }

    [Fact]
    public void one_person_room_with_one_listening_agent_gets_a_required_turn_and_is_not_engaged_again()
    {
        // Nobody else is here to be talked to, so a message that names nobody can only be for the agent. The sole-person rule
        // decides this (not the listening path, which cannot give anyone a turn here); the agent is already listening, so not engaged again.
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
        var d = InSharedRoom("Are you listening?", both, people: [], agents: [Carlos, Sage]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false), new PlannedTurn("sage", TurnMode.Optional, false)]);
        d.Engage.ShouldBeEmpty("both are listening already");
    }

    [Fact]
    public void one_person_with_two_agents_but_only_one_listening_still_gives_both_a_turn()
    {
        // Sage is in the room, not listening and not named: alone, an untagged message is for both agents.
        var d = InSharedRoom("Are you listening?", EngagedCarlos(), people: [], agents: [Carlos, Sage]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false), new PlannedTurn("sage", TurnMode.Optional, false)]);
        d.Engage.ShouldBe(["sage"]);
    }

    [Fact]
    public void alone_a_dismissed_agent_is_left_out_and_the_others_still_get_a_turn()
    {
        var d = InSharedRoom("Hey guys.", agents: [Carlos, Sage], dismissed: ["sage"]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]); // the one due turn is promoted
        d.Engage.ShouldBe(["carlos"]);
        d.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void alone_with_three_agents_one_dismissed_the_other_two_get_optional_turns()
    {
        var rex = new RoomAgent("rex", "Rex");
        var d = InSharedRoom("Hey guys.", agents: [Sage, rex, Carlos], dismissed: ["rex"]);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Optional, false), new PlannedTurn("sage", TurnMode.Optional, false)]);
        d.Engage.ShouldBe(["carlos", "sage"]);
    }

    [Fact]
    public void alone_with_every_agent_dismissed_nobody_gets_a_turn_and_nobody_is_engaged()
    {
        var d = InSharedRoom("Hey guys.", agents: [Carlos, Sage], dismissed: ["carlos", "sage"]);
        d.Turns.ShouldBeEmpty();
        d.Engage.ShouldBeEmpty();
        d.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void alone_a_dismissed_agent_that_is_named_still_answers()
    {
        var d = InSharedRoom("@sage are you there?", agents: [Carlos, Sage], dismissed: ["sage"]);
        d.Turns.ShouldBe([new PlannedTurn("sage", TurnMode.Required, false)]);
        d.Engage.ShouldBe(["sage"]);
    }

    [Fact]
    public void private_room_is_unchanged_by_the_alone_rule()
    {
        var d = A.Decide("Hey guys.", RoomKind.Private, [Carlos, Sage], [], new Dictionary<string, Engagement>(), Now, Settings);
        d.Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]);
        d.Engage.ShouldBeEmpty();
    }

    private static readonly RoomAgent Bill = new("bill", "Bill");
    private static readonly RoomAgent Scout = new("scout", "Scout");

    private static Dictionary<string, Engagement> Listening(params string[] ids) =>
        ids.ToDictionary(id => id, _ => new Engagement { EngagedAt = Now - TimeSpan.FromMinutes(1), LastActivity = Now - TimeSpan.FromMinutes(1) });

    private static AddressingDecision ListenersAmong(string text, string[] people, params RoomAgent[] agents) =>
        InSharedRoom(text, Listening(agents.Select(a => a.Id).ToArray()), people, agents);

    [Theory]
    [InlineData("@claude how'd it going")]
    [InlineData("@Claude how'd it going")]
    [InlineData("how'd it going @claude?")]
    [InlineData("Claude, how'd it going")] // the bare name, as before
    public void naming_a_person_with_or_without_the_at_sign_keeps_listening_agents_out(string text)
    {
        ListenersAmong(text, ["Claude"], Bill, Scout).Turns.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("mail jeff@claude.com about it")]
    [InlineData("see x.io/@claude for that")]
    public void a_person_name_inside_an_email_or_a_path_does_not_count_so_listeners_still_answer(string text)
    {
        ListenersAmong(text, ["Claude"], Bill, Scout).Turns
            .ShouldBe([new PlannedTurn("bill", TurnMode.Optional, false), new PlannedTurn("scout", TurnMode.Optional, false)]);
    }

    [Fact]
    public void at_naming_an_agent_still_addresses_it()
    {
        InSharedRoom("@carlos you there?", people: ["Amanda"]).Turns.ShouldBe([new PlannedTurn("carlos", TurnMode.Required, false)]);
    }

    [Fact]
    public void naming_a_person_and_an_agent_leaves_only_the_named_agent_to_answer()
    {
        var d = ListenersAmong("@claude and @bill, thoughts?", ["Claude"], Bill, Scout);
        d.Turns.ShouldBe([new PlannedTurn("bill", TurnMode.Required, false)]);
    }

    [Fact]
    public void at_the_whole_multi_word_display_name_names_the_person()
    {
        // Two Amandas: the first word names neither, so only the whole display name can keep the listener out.
        ListenersAmong("@Amanda Smith how'd it go", ["Amanda Smith", "Amanda Jones"], Bill).Turns.ShouldBeEmpty();
    }

    [Fact]
    public void the_first_word_clash_check_ignores_case()
    {
        var billBot = new RoomAgent("bill-bot", "bill");
        InSharedRoom("@Bill how'd it go", Listening("scout"), ["Bill Evans"], [billBot, Scout]).Turns
            .ShouldBe([new PlannedTurn("scout", TurnMode.Optional, false)]);
    }

    [Fact]
    public void a_display_name_with_regex_metacharacters_is_matched_literally()
    {
        // Two Anns, so only the whole display name can name either of them.
        ListenersAmong("@Ann (QA) how'd it go", ["Ann (QA)", "Ann Lee"], Bill).Turns.ShouldBeEmpty();
        ListenersAmong("@Ann QA how'd it go", ["Ann (QA)", "Ann Lee"], Bill).Turns.ShouldBe([new PlannedTurn("bill", TurnMode.Optional, false)]);
    }

    [Fact]
    public void at_the_first_word_of_a_display_name_names_the_person_when_nobody_else_shares_it()
    {
        ListenersAmong("@amanda how'd it go", ["Amanda Smith"], Bill).Turns.ShouldBeEmpty();
    }

    [Fact]
    public void at_a_first_word_two_people_share_names_neither_so_listeners_answer()
    {
        ListenersAmong("@amanda how'd it go", ["Amanda Smith", "Amanda Jones"], Bill).Turns
            .ShouldBe([new PlannedTurn("bill", TurnMode.Optional, false)]);
        ListenersAmong("@Amanda Jones how'd it go", ["Amanda Smith", "Amanda Jones"], Bill).Turns.ShouldBeEmpty();
    }

    [Fact]
    public void at_a_first_word_an_agent_shares_does_not_name_the_person()
    {
        var billBot = new RoomAgent("bill-bot", "Bill");
        InSharedRoom("@bill how'd it go", Listening("scout"), ["Bill Evans"], [billBot, Scout]).Turns
            .ShouldBe([new PlannedTurn("scout", TurnMode.Optional, false)]);
    }

    [Fact]
    public void alone_in_the_room_an_at_name_of_nobody_is_unchanged()
    {
        InSharedRoom("@claude how'd it going", agents: [Bill, Scout]).Turns
            .ShouldBe([new PlannedTurn("bill", TurnMode.Optional, false), new PlannedTurn("scout", TurnMode.Optional, false)]);
    }
}

public class ConversationThreadTests
{
    [Fact]
    public void only_a_dismissal_is_remembered_and_naming_the_agent_clears_it()
    {
        var t = new ConversationThread();
        var by = Guid.NewGuid();
        t.Apply(new AgentEngaged("carlos", by, Guid.NewGuid(), T0));
        t.Apply(new AgentEngaged("sage", by, Guid.NewGuid(), T0));
        t.Apply(new AgentEngaged("rex", by, Guid.NewGuid(), T0));

        t.Apply(new AgentDisengaged("carlos", DisengageReason.Dismissed, by, T0.AddMinutes(1)));
        t.Apply(new AgentDisengaged("sage", DisengageReason.Idle, null, T0.AddMinutes(60)));
        t.Apply(new AgentDisengaged("rex", DisengageReason.Drift, null, T0.AddMinutes(2)));

        t.Engaged.ShouldBeEmpty();
        t.Dismissed.ShouldBe(["carlos"]);

        t.Apply(new AgentEngaged("carlos", by, Guid.NewGuid(), T0.AddMinutes(3)));
        t.Dismissed.ShouldBeEmpty();
        t.Engaged.ShouldContainKey("carlos");
    }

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
