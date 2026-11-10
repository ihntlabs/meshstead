using Meshstead.Rooms;

namespace Meshstead.Core.Tests;

public class TurnProgressTests
{
    private static OpenCall Running(string id = "c1") => new() { Step = 1, CallId = id, Tool = "t", ArgumentsJson = "{}" };
    private static OpenCall Awaiting(string id = "c1") => new() { Step = 1, CallId = id, Tool = "t", ArgumentsJson = "{}", AwaitingApproval = true };

    [Fact]
    public void a_running_call_means_wait()
    {
        // Even beside a call that is waiting on a person: a running call will report back and move the turn.
        TurnProgress.After(TurnStatus.Started, [Running("c1")]).ShouldBe(NextMove.Wait);
        TurnProgress.After(TurnStatus.Started, [Running("c1"), Awaiting("c2")]).ShouldBe(NextMove.Wait);
        TurnProgress.After(TurnStatus.AwaitingApproval, [Running("c1"), Awaiting("c2")]).ShouldBe(NextMove.Wait);
    }

    [Fact]
    public void only_awaiting_calls_on_a_started_turn_means_park() =>
        TurnProgress.After(TurnStatus.Started, [Awaiting("c1"), Awaiting("c2")]).ShouldBe(NextMove.Park);

    [Fact]
    public void only_awaiting_calls_on_a_parked_turn_means_wait() =>
        TurnProgress.After(TurnStatus.AwaitingApproval, [Awaiting("c1")]).ShouldBe(NextMove.Wait);

    [Fact]
    public void no_open_calls_on_a_parked_turn_means_resume() =>
        TurnProgress.After(TurnStatus.AwaitingApproval, []).ShouldBe(NextMove.Resume);

    [Fact]
    public void no_open_calls_on_a_started_turn_means_decide() =>
        TurnProgress.After(TurnStatus.Started, []).ShouldBe(NextMove.Decide);

    [Fact]
    public void a_finished_turn_means_wait()
    {
        foreach (var status in new[] { TurnStatus.Queued, TurnStatus.Completed, TurnStatus.Failed, TurnStatus.Passed, TurnStatus.Skipped })
        {
            TurnProgress.After(status, []).ShouldBe(NextMove.Wait, status.ToString());
            TurnProgress.After(status, [Awaiting()]).ShouldBe(NextMove.Wait, status.ToString());
        }
    }
}
