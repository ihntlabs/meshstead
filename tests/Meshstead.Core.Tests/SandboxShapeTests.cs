using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>Whether this sandbox runs each machine as a microVM whose guest runs containers: what the prompt and the admin page follow.</summary>
public class SandboxShapeTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static SandboxStatus Status(string? isolation, bool guestCompose) =>
        new("1", true, [], SandboxProtocol.Current, new MachineInfo(1024, 0, 0, true, guestCompose), isolation);

    [Fact]
    public async Task It_follows_the_status_and_asks_again_after_five_minutes()
    {
        var clock = new Clock();
        var answers = new Queue<SandboxStatus>([Status(SandboxIsolation.MicroVm, true), Status(SandboxIsolation.Containers, true)]);
        var calls = 0;
        var shape = new SandboxShape(_ => { calls++; return Task.FromResult(answers.Dequeue()); }, clock);

        (await shape.MicroVmContainersAsync(default)).ShouldBeTrue();
        clock.Now += TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1);
        (await shape.MicroVmContainersAsync(default)).ShouldBeTrue();
        calls.ShouldBe(1);
        clock.Now += TimeSpan.FromSeconds(1);
        (await shape.MicroVmContainersAsync(default)).ShouldBeFalse();
        calls.ShouldBe(2);
    }

    [Fact]
    public async Task It_keeps_the_last_answer_when_the_sandbox_is_away()
    {
        var clock = new Clock();
        var calls = 0;
        var shape = new SandboxShape(_ => ++calls == 1 ? Task.FromResult(Status(SandboxIsolation.MicroVm, true)) : throw new SandboxUnavailableException("away"), clock);
        (await shape.MicroVmContainersAsync(default)).ShouldBeTrue();
        clock.Now += TimeSpan.FromMinutes(5);
        (await shape.MicroVmContainersAsync(default)).ShouldBeTrue();
        clock.Now += TimeSpan.FromSeconds(29);
        (await shape.MicroVmContainersAsync(default)).ShouldBeTrue();
        calls.ShouldBe(2, "no second try within 30 s of a failure");

        (await new SandboxShape(_ => throw new SandboxUnavailableException("away"), clock).MicroVmContainersAsync(default)).ShouldBeFalse();
        (await new SandboxShape(_ => Task.FromResult(Status(SandboxIsolation.MicroVm, false)), clock).MicroVmContainersAsync(default)).ShouldBeFalse("an older guest has only the containers label");
    }
}
