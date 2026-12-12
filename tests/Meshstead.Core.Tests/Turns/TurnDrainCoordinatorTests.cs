using Meshstead.Turns;
using Shouldly;

namespace Meshstead.Core.Tests.Turns;

public class TurnDrainCoordinatorTests
{
    [Fact]
    public async Task begin_drain_waits_for_in_flight_leases_and_completes_cleanly()
    {
        var coordinator = new TurnDrainCoordinator(TimeSpan.FromSeconds(5));
        coordinator.TryEnterStep(out var lease).ShouldBeTrue();
        lease.ShouldNotBeNull();
        coordinator.ActiveCount.ShouldBe(1);

        var drainTask = coordinator.BeginDrainAsync();
        coordinator.IsStopping.ShouldBeTrue();
        drainTask.IsCompleted.ShouldBeFalse();

        // New steps arriving while draining are rejected so handlers defer them.
        coordinator.TryEnterStep(out var rejected).ShouldBeFalse();
        rejected.ShouldBeNull();

        lease.Dispose();
        var result = await drainTask;
        result.InitialActive.ShouldBe(1);
        result.RemainingActive.ShouldBe(0);
        result.TimedOut.ShouldBeFalse();
        coordinator.ActiveCount.ShouldBe(0);
    }

    [Fact]
    public async Task begin_drain_returns_immediately_when_idle()
    {
        var coordinator = new TurnDrainCoordinator(TimeSpan.FromSeconds(5));
        var result = await coordinator.BeginDrainAsync();

        result.InitialActive.ShouldBe(0);
        result.RemainingActive.ShouldBe(0);
        result.TimedOut.ShouldBeFalse();
        coordinator.IsStopping.ShouldBeTrue();
    }

    [Fact]
    public async Task begin_drain_times_out_cleanly_when_lease_exceeds_budget()
    {
        var coordinator = new TurnDrainCoordinator(TimeSpan.FromSeconds(1));
        using var active = coordinator.EnterActive();
        coordinator.ActiveCount.ShouldBe(1);

        var result = await coordinator.BeginDrainAsync();
        result.InitialActive.ShouldBe(1);
        result.RemainingActive.ShouldBe(1);
        result.TimedOut.ShouldBeTrue();
    }

    [Fact]
    public void clamp_timeout_enforces_bounds()
    {
        TurnDrainCoordinator.ClampTimeout(TimeSpan.Zero).ShouldBe(TimeSpan.FromSeconds(1));
        TurnDrainCoordinator.ClampTimeout(TimeSpan.FromSeconds(-10)).ShouldBe(TimeSpan.FromSeconds(1));
        TurnDrainCoordinator.ClampTimeout(TimeSpan.FromSeconds(25)).ShouldBe(TimeSpan.FromSeconds(25));
        TurnDrainCoordinator.ClampTimeout(TimeSpan.FromSeconds(999)).ShouldBe(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public void disposing_lease_twice_only_decrements_once()
    {
        var coordinator = new TurnDrainCoordinator(TimeSpan.FromSeconds(5));
        coordinator.TryEnterStep(out var first).ShouldBeTrue();
        coordinator.TryEnterStep(out var second).ShouldBeTrue();
        coordinator.ActiveCount.ShouldBe(2);

        first!.Dispose();
        first.Dispose();
        coordinator.ActiveCount.ShouldBe(1);

        second!.Dispose();
        coordinator.ActiveCount.ShouldBe(0);
    }
}
