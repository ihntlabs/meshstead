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

    [Fact]
    public void another_agent_sent_away_does_not_stop_this_one()
    {
        var thread = Thread(Listening.Dismissed);

        thread.SentAway(new TurnRecord { Id = Guid.NewGuid(), Agent = "sage", Mode = TurnMode.Optional }).ShouldBeFalse();
    }
}
