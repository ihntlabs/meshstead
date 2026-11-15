using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

/// <summary>The one stop rule (<see cref="ConversationThread.SentAway"/>): a listening turn whose agent a person sent away.</summary>
public class SentAwayTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid Person = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    public enum Listening { Dismissed, Engaged, Lapsed }

    /// <summary>A thread where jules was named, then (as the row says) sent away, left listening, or lapsed by drift.</summary>
    private static ConversationThread Thread(Listening listening)
    {
        var thread = new ConversationThread { Id = Guid.NewGuid() };
        thread.Apply(new AgentEngaged("jules", Person, Guid.NewGuid(), T0));
        if (listening == Listening.Dismissed) thread.Apply(new AgentDisengaged("jules", DisengageReason.Dismissed, Person, T0.AddMinutes(1)));
        if (listening == Listening.Lapsed) thread.Apply(new AgentDisengaged("jules", DisengageReason.Drift, null, T0.AddMinutes(1)));
        return thread;
    }

    [Theory]
    [InlineData(TurnMode.Optional, Listening.Dismissed, true)]
    [InlineData(TurnMode.Optional, Listening.Engaged, false)]
    [InlineData(TurnMode.Optional, Listening.Lapsed, false)]
    [InlineData(TurnMode.Required, Listening.Dismissed, false)]
    [InlineData(TurnMode.Required, Listening.Engaged, false)]
    [InlineData(TurnMode.Required, Listening.Lapsed, false)]
    [InlineData(null, Listening.Dismissed, false)]
    [InlineData(null, Listening.Engaged, false)]
    [InlineData(null, Listening.Lapsed, false)]
    public void sent_away_stops_only_a_listening_turn_whose_agent_was_dismissed(TurnMode? mode, Listening listening, bool stops)
    {
        var thread = Thread(listening);
        // The rows' premise: a lapse is in neither set, a Send away only in Dismissed.
        thread.Engaged.ContainsKey("jules").ShouldBe(listening == Listening.Engaged);
        thread.Dismissed.Contains("jules").ShouldBe(listening == Listening.Dismissed);

        thread.SentAway(new TurnRecord { Id = Guid.NewGuid(), Agent = "jules", Mode = mode }).ShouldBe(stops);
    }

    /// <summary>
    /// F1: jules is sent away at T0+1m and named again at T0+2m. Naming brings it back for turns that start after; a listening turn
    /// that had started by the Send away stays stopped. A named turn is never stopped.
    /// </summary>
    [Theory]
    [InlineData(TurnMode.Optional, 30, true)]   // running when it was sent away
    [InlineData(TurnMode.Optional, 60, true)]   // started in the same instant: at or before
    [InlineData(TurnMode.Optional, 61, false)]  // started after the Send away (an agent sent away gets no turn until it is named again)
    [InlineData(TurnMode.Optional, 180, false)] // started after it was named again
    [InlineData(TurnMode.Required, 30, false)]
    public void naming_the_agent_again_does_not_bring_back_the_turn_it_was_sent_away_from(TurnMode mode, int startedAtSeconds, bool stops)
    {
        var thread = Thread(Listening.Dismissed);
        thread.Apply(new AgentEngaged("jules", Person, Guid.NewGuid(), T0.AddMinutes(2)));
        // The premise: named again, so no longer in Dismissed, and the Send away's time is kept.
        thread.Dismissed.ShouldNotContain("jules");
        thread.DismissedAt["jules"].ShouldBe(T0.AddMinutes(1));

        thread.SentAway(new TurnRecord { Id = Guid.NewGuid(), Agent = "jules", Mode = mode, StartedAt = T0.AddSeconds(startedAtSeconds) }).ShouldBe(stops);
    }

    /// <summary>
    /// A second Send away moves the time on: jules is sent away (+1m), named (+2m), starts a new listening job (+3m), is sent away
    /// again (+4m) and named again (+5m). The new job is stopped, because it started before the second Send away.
    /// </summary>
    [Fact]
    public void a_second_send_away_stops_the_job_started_after_the_first()
    {
        var thread = Thread(Listening.Dismissed);
        thread.Apply(new AgentEngaged("jules", Person, Guid.NewGuid(), T0.AddMinutes(2)));
        var job = new TurnRecord { Id = Guid.NewGuid(), Agent = "jules", Mode = TurnMode.Optional, StartedAt = T0.AddMinutes(3) };
        thread.SentAway(job).ShouldBeFalse("the premise: started after the first Send away and the re-naming");

        thread.Apply(new AgentDisengaged("jules", DisengageReason.Dismissed, Person, T0.AddMinutes(4)));
        thread.Apply(new AgentEngaged("jules", Person, Guid.NewGuid(), T0.AddMinutes(5)));

        thread.DismissedAt["jules"].ShouldBe(T0.AddMinutes(4));
        thread.SentAway(job).ShouldBeTrue();
    }

    /// <summary>A snapshot stored before <see cref="ConversationThread.DismissedAt"/> holds only <see cref="ConversationThread.Dismissed"/>: that alone still stops.</summary>
    [Fact]
    public void a_thread_without_dismissal_times_still_stops_by_dismissed_alone()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), Dismissed = ["jules"] };
        thread.DismissedAt.ShouldBeEmpty();

        thread.SentAway(new TurnRecord { Id = Guid.NewGuid(), Agent = "jules", Mode = TurnMode.Optional, StartedAt = T0 }).ShouldBeTrue();
    }

    [Fact]
    public void another_agent_sent_away_does_not_stop_this_one()
    {
        var thread = Thread(Listening.Dismissed);

        thread.SentAway(new TurnRecord { Id = Guid.NewGuid(), Agent = "sage", Mode = TurnMode.Optional }).ShouldBeFalse();
    }
}
