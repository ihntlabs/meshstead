using System.Diagnostics;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.TestSupport.SandboxContract;

/// <summary>
/// The limits a command runs under, as the core sees them: the output cap, the timeout (which ends a child that ignores TERM too),
/// the core giving up on a request (which ends its command), and the machine's memory (a command that takes more ends
/// <see cref="RunEnd.OutOfMemory"/>, and the machine still answers).
/// </summary>
public abstract class LimitContract : IAsyncLifetime
{
    private ContractFixture _sandbox = null!;

    protected abstract Task<ContractFixture> StartAsync();

    protected ContractFixture Sandbox => _sandbox;

    public async ValueTask InitializeAsync() => _sandbox = await StartAsync();
    public async ValueTask DisposeAsync() => await _sandbox.DisposeAsync();

    [Fact]
    public async Task output_past_the_cap_is_cut_at_the_cap()
    {
        var result = await Sandbox.RunAsync(ContractFixture.NewKey("person"), "head -c 1500000 /dev/zero | tr '\\0' a");
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.Length.ShouldBe(SandboxLimits.MaxOutputBytes);
        result.OutputCut.ShouldBeTrue();

        var under = await Sandbox.RunAsync(ContractFixture.NewKey("person"), "head -c 1000 /dev/zero | tr '\\0' a");   // control
        under.Stdout.Length.ShouldBe(1000);
        under.OutputCut.ShouldBeFalse();
    }

    [Fact]
    public async Task the_timeout_ends_the_command_and_a_child_that_ignores_term()
    {
        var key = ContractFixture.NewKey("person");
        var clock = Stopwatch.StartNew();
        var result = await Sandbox.RunAsync(key, "bash -c 'trap \"\" TERM; exec sleep 3071' & sleep 3070", seconds: 3);
        clock.Stop();

        result.End.ShouldBe(RunEnd.TimedOut);
        result.ExitCode.ShouldBeOneOf(124, 137);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
        (await Sandbox.GoneWithinAsync(key, "sleep 307[1]", TimeSpan.FromSeconds(10))).ShouldBe(0, "the child that ignored TERM is still running");
        (await Sandbox.CountAsync(key, "sleep 307[0]")).ShouldBe(0);
        (await Sandbox.RunAsync(key, "echo ok")).Stdout.ShouldBe("ok\n");   // control: the machine still runs commands
    }

    [Fact]
    public async Task a_request_the_core_gives_up_on_ends_its_command()
    {
        var key = ContractFixture.NewKey("person");
        (await Sandbox.RunAsync(key, "true")).ExitCode.ShouldBe(0);
        using var abandon = new CancellationTokenSource();
        var running = Sandbox.PostRunAsync(key, "sleep 3072", seconds: 300, ct: abandon.Token);
        var clock = Stopwatch.StartNew();
        while (await Sandbox.CountAsync(key, "sleep 307[2]") == 0 && clock.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(250);
        // The command and what runs it (a wrapper's command line names it too).
        (await Sandbox.CountAsync(key, "sleep 307[2]")).ShouldBeGreaterThan(0, "control: the command was running");

        await abandon.CancelAsync();
        try
        {
            (await running).Dispose();
            throw new Xunit.Sdk.XunitException("The abandoned request was answered.");
        }
        catch (OperationCanceledException)
        {
            // The core's side of giving up.
        }
        (await Sandbox.GoneWithinAsync(key, "sleep 307[2]", TimeSpan.FromSeconds(15))).ShouldBe(0, "the abandoned command is still running");
    }

    [Fact]
    public async Task taking_more_memory_than_the_machine_has_ends_out_of_memory()
    {
        var key = ContractFixture.NewKey("person");
        // 2.5 GB in a 2 GB machine (ContractFixture.MemoryMb).
        var result = await Sandbox.RunAsync(key, "python3 -c \"b = b'x' * (2500 << 20); print('allocated')\"");
        result.End.ShouldBe(RunEnd.OutOfMemory);
        result.ExitCode.ShouldBe(137);
        result.Stdout.ShouldNotContain("allocated");

        var small = await Sandbox.RunAsync(key, "python3 -c \"b = b'x' * (200 << 20); print('allocated')\"");   // control
        small.Stdout.ShouldBe("allocated\n");
        small.End.ShouldBe(RunEnd.Exited);
    }

    /// <summary>
    /// The memory kills a command is judged by are its own machine's: a kill in another workspace while it runs does not make its own
    /// 137 out of memory. A count of the whole computer's kills (<c>/proc/vmstat</c> has an <c>oom_kill</c> line too) would.
    /// </summary>
    [Fact]
    public async Task a_memory_kill_in_another_workspace_does_not_make_a_command_out_of_memory()
    {
        var (quiet, hog) = (ContractFixture.NewKey("person"), ContractFixture.NewKey("person"));
        (await Sandbox.RunAsync(hog, "true")).ExitCode.ShouldBe(0);   // its machine is up first
        var dying = Sandbox.RunAsync(quiet, "sleep 3073; kill -9 $$", seconds: 120);
        var clock = Stopwatch.StartNew();
        while (await Sandbox.CountAsync(quiet, "sleep 307[3]") == 0 && clock.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(250);
        (await Sandbox.CountAsync(quiet, "sleep 307[3]")).ShouldBeGreaterThan(0, "control: the quiet command was running");

        var killed = await Sandbox.RunAsync(hog, "python3 -c \"b = b'x' * (2500 << 20)\"");
        killed.End.ShouldBe(RunEnd.OutOfMemory, "control: the other workspace had a memory kill");
        // The quiet command now ends 137 by its own hand.
        (await Sandbox.RunAsync(quiet, "pkill -f '^sleep 307[3]$'")).ExitCode.ShouldBe(0);

        var result = await dying;
        result.ExitCode.ShouldBe(137);
        result.End.ShouldBe(RunEnd.Exited);
    }
}
