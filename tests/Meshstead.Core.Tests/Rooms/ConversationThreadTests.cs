using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

/// <summary>Aggregate tracking of pending required turns on <see cref="ConversationThread"/>.</summary>
public class ConversationThreadTests
{
    private static readonly DateTimeOffset T0 = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void turn_queued_tracks_only_required_turns_in_pending_required_turns()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var requiredTurn = Guid.NewGuid();
        var requiredMsg = Guid.NewGuid();
        var optionalTurn = Guid.NewGuid();
        var optionalMsg = Guid.NewGuid();

        thread.Apply(new TurnQueued(requiredTurn, "sage", requiredMsg, TurnMode.Required));
        thread.Apply(new TurnQueued(optionalTurn, "jules", optionalMsg, TurnMode.Optional));

        thread.LastQueued["sage"].ShouldBe(requiredMsg);
        thread.LastQueued["jules"].ShouldBe(optionalMsg);
        thread.PendingRequiredTurns.ShouldHaveSingleItem();
        thread.PendingRequiredTurns[requiredTurn].ShouldBe("sage");
        thread.PendingRequiredTurns.ContainsKey(optionalTurn).ShouldBeFalse();
    }

    [Fact]
    public void pending_required_turn_is_removed_on_start_skip_and_end()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var startedTurn = Guid.NewGuid();
        var skippedTurn = Guid.NewGuid();
        var completedTurn = Guid.NewGuid();
        var failedTurn = Guid.NewGuid();
        var passedTurn = Guid.NewGuid();

        foreach (var id in new[] { startedTurn, skippedTurn, completedTurn, failedTurn, passedTurn })
            thread.Apply(new TurnQueued(id, "sage", Guid.NewGuid(), TurnMode.Required));

        thread.PendingRequiredTurns.Count.ShouldBe(5);

        thread.Apply(new TurnStarted(startedTurn, Guid.NewGuid(), "sage", Guid.NewGuid(), At: T0));
        thread.PendingRequiredTurns.ContainsKey(startedTurn).ShouldBeFalse();

        thread.Apply(new TurnSkipped(skippedTurn, "sage", Guid.NewGuid(), "superseded"));
        thread.PendingRequiredTurns.ContainsKey(skippedTurn).ShouldBeFalse();

        thread.Apply(new TurnCompleted(completedTurn));
        thread.PendingRequiredTurns.ContainsKey(completedTurn).ShouldBeFalse();

        thread.Apply(new TurnFailed(failedTurn, "error"));
        thread.PendingRequiredTurns.ContainsKey(failedTurn).ShouldBeFalse();

        thread.Apply(new TurnPassed(passedTurn, null));
        thread.PendingRequiredTurns.ShouldBeEmpty();
    }
}
