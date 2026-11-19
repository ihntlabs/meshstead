using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Handler.Abstractions;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>Time, process, output and memory limits on a command, on real rootless Podman.</summary>
[Collection("podman")]
public sealed class RunLimitTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();
    private PodmanSandboxRunner _runner = null!;

    public async ValueTask InitializeAsync()
    {
        // These rows are about a container that is not kept (removed when its stuck command is alone, replaced when bombed), which a
        // room's was until Task 6; a room's machine is kept now (stopped, and restarted for its pids: MachineLifecycleTests), so this
        // runner turns keeping off, the setting under which a room's container still takes this path.
        _runner = await podman.StartRunnerAsync(_prefix, configure: s => s.KeepStopped = false);
        (await Run("true")).ExitCode.ShouldBe(0);   // the container exists before any timed command starts
    }

    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    [Fact]
    public async Task a_command_over_its_time_is_killed_and_its_children_too()
    {
        var clock = Stopwatch.StartNew();
        var running = Run("(sleep 3011 &) ; sleep 3011", seconds: 2);

        // Control: while it runs, both sleeps are there to be found.
        await Task.Delay(TimeSpan.FromSeconds(1));
        (await Count("sleep 3011")).ShouldBe(2);

        var result = await running;
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        result.TimedOut.ShouldBeTrue();
        (await Count("sleep 3011")).ShouldBe(0);
    }

    [Fact]
    public async Task a_command_that_ignores_term_is_still_stopped()
    {
        var clock = Stopwatch.StartNew();
        var running = Run("trap '' TERM; sleep 3012", seconds: 2);
        await Task.Delay(TimeSpan.FromSeconds(1));
        (await Count("sleep 3012")).ShouldBe(1);   // control

        var result = await running;
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        result.TimedOut.ShouldBeTrue();
        (await Count("sleep 3012")).ShouldBe(0);
    }

    /// <summary>A plain background child and one that ignores TERM, each writing a marker in /workspace after 5 s.</summary>
    private const string Children =
        "bash -c 'sleep 5.01; touch plain.done' & (trap '' TERM; sleep 5.02; touch stubborn.done) & ";

    [Fact]
    public async Task a_timed_out_commands_children_are_killed_even_one_that_ignores_term()
    {
        // Control: given the time, the same children do finish, so a marker shows a child that survived.
        (await Run(Children + "wait", seconds: 30)).ExitCode.ShouldBe(0);
        (await Run("test -e plain.done && test -e stubborn.done")).ExitCode.ShouldBe(0);
        (await Run("rm plain.done stubborn.done")).ExitCode.ShouldBe(0);

        var clock = Stopwatch.StartNew();
        var result = await Run(Children + "sleep 60", seconds: 2);
        result.TimedOut.ShouldBeTrue();
        // TERM at 2 s, KILL at most 2 s later; the children would have written their markers at 5 s.
        var wait = TimeSpan.FromSeconds(7) - clock.Elapsed;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        (await Run("test -e plain.done")).ExitCode.ShouldBe(1);
        (await Run("test -e stubborn.done")).ExitCode.ShouldBe(1);
        (await Count("sleep 5.01")).ShouldBe(0);
        (await Count("sleep 5.02")).ShouldBe(0);
    }

    [Fact]
    public async Task a_timed_out_command_does_not_kill_another_command_in_its_workspace()
    {
        var sibling = Run("sleep 20.03; echo done", seconds: 60);
        await Task.Delay(TimeSpan.FromSeconds(1));
        (await Count("sleep 20.03")).ShouldBe(1);   // control

        var clock = Stopwatch.StartNew();
        (await Run(Children + "sleep 60", seconds: 2)).TimedOut.ShouldBeTrue();

        // The sibling keeps the container, so removing it cannot be what ends the children: only the group killer can.
        // Its grace is over when the run returns, so even the child that ignored TERM is gone by then.
        await GoneWithin("sleep 5.01", TimeSpan.FromSeconds(1));
        await GoneWithin("sleep 5.02", TimeSpan.FromSeconds(1));
        // A child that survived would write its marker at 5 s; watch past the timeout (2 s), the grace (2 s) and 5 s more.
        while (clock.Elapsed < TimeSpan.FromSeconds(2 + 2 + 5))
        {
            (await Run("test -e plain.done")).ExitCode.ShouldBe(1);
            (await Run("test -e stubborn.done")).ExitCode.ShouldBe(1);
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        // The sibling is still where it was, holding the container all along.
        (await Count("sleep 20.03")).ShouldBe(1);
        (await Run("pkill -f '^sleep 20.03$'")).ExitCode.ShouldBe(0);
        var result = await sibling;
        result.ExitCode.ShouldBe(0);
        result.Stdout.ShouldBe("done\n");
    }

    [Fact]
    public async Task a_timed_out_command_that_fills_the_pids_limit_with_term_ignoring_children_does_not_outlive_it()
    {
        var id = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        var limit = podman.Settings(_prefix).PidsLimit;
        // The command's own sleep starts first; then a child that ignores TERM forks until the limit stops it, and takes
        // back every slot that comes free within a millisecond. A killer that forks to check on the group fails there; this
        // proves the killer forks nothing. (The fallback when the killer fails is proven by the test below.)
        var running = Run("(trap '' TERM; sleep 0.5; exec python3 -c \"$Filler\") & sleep 60".Replace("$Filler", Filler), seconds: 4);

        // Control: before the timeout, the filler holds the container at its limit.
        await Task.Delay(TimeSpan.FromSeconds(3));
        (await Pids(id)).ShouldBeGreaterThan(limit / 2);

        (await running).TimedOut.ShouldBeTrue();
        await Task.Delay(TimeSpan.FromSeconds(1));
        // The killer started and killed the group, so the container was kept (removing it is the fallback when the
        // killer fails, proven by the test below).
        (await Exists(id)).ShouldBeTrue("the killer failed and the container was removed");
        (await Pids(id)).ShouldBeLessThan(8);
    }

    [Fact]
    public async Task a_group_killer_that_is_killed_leaves_the_container_removed_when_it_is_alone()
    {
        var id = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        // A TERM-ignoring child keeps the killer waiting; a watcher in its own session (so the group kill cannot reach it)
        // kills the killer, which then exits non-zero.
        var watcher = "setsid bash -c 'while :; do pkill -KILL -f \"[k]ill -0 --\"; sleep 0.02; done' >/dev/null 2>&1 &";
        var result = await Run("(trap '' TERM; sleep 3017) & " + watcher + " sleep 60", seconds: 2);
        result.TimedOut.ShouldBeTrue();
        (await Exists(id)).ShouldBeFalse();
    }

    /// <summary>Forks sleeps (which inherit the ignored TERM) until the pids limit, and retries a failed fork at once.</summary>
    private const string Filler =
        "import os, time\n" +
        "while True:\n" +
        "    try:\n" +
        "        if os.fork() == 0: os.execv('/usr/bin/sleep', ['sleep', '3016'])\n" +
        "    except OSError: time.sleep(0.001)\n";

    private async Task<bool> Exists(string id)
    {
        try
        {
            await podman.Docker.Containers.InspectContainerAsync(id);
            return true;
        }
        catch (Docker.DotNet.DockerContainerNotFoundException)
        {
            return false;
        }
    }

    [Fact]
    public async Task a_command_is_stopped_at_its_own_limit_not_at_the_end_of_the_request()
    {
        var clock = Stopwatch.StartNew();
        var result = await _runner.RunAsync(new RunSpec(_key, ["bash", "-lc", "sleep 3015"], null, TimeSpan.FromSeconds(22),
            SandboxLimits.MaxOutputBytes, null, CommandLimit: TimeSpan.FromSeconds(2)), CancellationToken.None);
        clock.Stop();

        result.TimedOut.ShouldBeTrue();
        clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(1.5));   // control: it did run
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(6));        // about 2, not 22
    }

    [Fact]
    public async Task a_request_abandoned_by_the_core_stops_its_command()
    {
        using var abandon = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var running = Run("sleep 3013", seconds: 300, ct: abandon.Token);
        await Task.Delay(TimeSpan.FromSeconds(1));
        (await Count("sleep 3013")).ShouldBe(1);   // control

        abandon.CancelAfter(TimeSpan.FromSeconds(1));
        await Should.ThrowAsync<OperationCanceledException>(() => running);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        (await Count("sleep 3013")).ShouldBe(0);
    }

    [Fact]
    public async Task the_command_gets_only_what_is_left_of_the_budget()
    {
        var slow = await podman.StartRunnerAsync(_prefix, new SlowStart(TimeSpan.FromSeconds(3)));
        var clock = Stopwatch.StartNew();
        var result = await PodmanFixture.Bash(slow, _key, "sleep 3014", seconds: 5);
        clock.Stop();

        result.TimedOut.ShouldBeTrue();
        clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(4.5));   // control: the command did run for what was left
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(7));        // about 5, not 3 + 5
    }

    [Fact]
    public async Task a_budget_used_up_before_the_container_is_ready_starts_nothing()
    {
        var slow = await podman.StartRunnerAsync(_prefix, new SlowStart(TimeSpan.FromSeconds(3)));
        var result = await PodmanFixture.Bash(slow, _key, "touch started", seconds: 2);
        result.TimedOut.ShouldBeTrue();
        result.End.ShouldBe(RunEnd.NotStarted);   // not a made-up exit 124: nothing ran
        (await Run("test -e started")).ExitCode.ShouldBe(1);
        // Control: with a budget that outlasts the delay, it runs.
        (await PodmanFixture.Bash(slow, _key, "touch started", seconds: 10)).ExitCode.ShouldBe(0);
        (await Run("test -e started")).ExitCode.ShouldBe(0);
    }

    [Fact]
    public async Task a_fork_bomb_is_stopped_by_the_pid_limit()
    {
        var id = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        var clock = Stopwatch.StartNew();
        // setsid: the bomb leaves the command's process group, so the runner's group kill cannot end it first and the
        // pid limit is what has to hold it. (Left in the group, a bomb sometimes dies with its command, which is safe but
        // proves nothing about the limit; the full suite's load made that race flaky.)
        await Run("setsid -f bash -c ':(){ :|:& };:' >/dev/null 2>&1 </dev/null", seconds: 10);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(12));

        // Control: the bomb outlived its command and holds the container at its limit, where nothing more can start.
        // A model's next call comes seconds later; give the bomb that long to fill it.
        await Task.Delay(TimeSpan.FromSeconds(2));
        var pids = await Pids(id);
        pids.ShouldBeGreaterThan(podman.Settings(_prefix).PidsLimit / 2);
        pids.ShouldBeLessThanOrEqualTo(podman.Settings(_prefix).PidsLimit);

        var after = await Run("echo ok");
        after.ExitCode.ShouldBe(0, after.Stderr);
        after.Stdout.ShouldBe("ok\n");
        var replaced = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        replaced.ShouldNotBe(id, "the bombed container was reused");
        (await Pids(replaced)).ShouldBeLessThan(16);   // the bomb did not come along
    }

    private async Task<long> Pids(string id)
    {
        var stats = new LastStats();
        await podman.Docker.Containers.GetContainerStatsAsync(id, new ContainerStatsParameters { Stream = false, OneShot = true }, stats);
        return (long)(stats.Value!.PidsStats!.Current ?? 0);
    }

    private sealed class LastStats : IProgress<ContainerStatsResponse>
    {
        public ContainerStatsResponse? Value { get; private set; }
        public void Report(ContainerStatsResponse value) => Value = value;
    }

    [Fact]
    public async Task output_is_cut_at_the_cap()
    {
        var result = await Run("yes | head -c 3000000");
        result.ExitCode.ShouldBe(0);
        Encoding.UTF8.GetByteCount(result.Stdout).ShouldBe(SandboxLimits.MaxOutputBytes);
        result.OutputCut.ShouldBeTrue();
        result.Stdout.ShouldStartWith("y\ny\n");   // the process-group line is not part of the output

        // Control: output at the cap is not cut.
        var exact = await Run($"yes | head -c {SandboxLimits.MaxOutputBytes}");
        Encoding.UTF8.GetByteCount(exact.Stdout).ShouldBe(SandboxLimits.MaxOutputBytes);
        exact.OutputCut.ShouldBeFalse();
    }

    [Fact]
    public async Task stderr_is_cut_at_its_own_cap()
    {
        var result = await Run("yes | head -c 3000000 >&2; echo out");
        result.Stdout.ShouldBe("out\n");
        Encoding.UTF8.GetByteCount(result.Stderr).ShouldBe(SandboxLimits.MaxOutputBytes);
        result.OutputCut.ShouldBeTrue();
    }

    [Fact]
    public async Task output_that_is_not_utf8_is_replaced_not_thrown()
    {
        var result = await Run("head -c 100000 /dev/urandom");
        result.ExitCode.ShouldBe(0);
        result.Stdout.ShouldContain('�');
        // Control: UTF-8 comes back as written, NULs included.
        var text = await Run("printf 'h\\303\\251\\000z'");
        text.Stdout.ShouldBe("hé\0z");
    }

    [Fact]
    public async Task memory_over_the_limit_kills_the_command_not_the_service()
    {
        var result = await Run(OverTheLimit, seconds: 60);
        // Exactly 137 and OutOfMemory relies on the sealed limits' overcommit: the allocation is granted and the kernel's
        // memory killer ends it as it is touched. Under strict overcommit it would be refused instead (MemoryError, exit 1).
        result.ExitCode.ShouldBe(137);
        result.End.ShouldBe(RunEnd.OutOfMemory);
        // Control: well under the limit, the same allocation works.
        (await Run("python3 -c \"x = bytearray(200_000_000)\"", seconds: 60)).ExitCode.ShouldBe(0);
        (await Run("echo ok")).Stdout.ShouldBe("ok\n");
    }

    /// <summary>Allocates (and so touches) a gigabyte more than the workspace's memory limit.</summary>
    private string OverTheLimit => $"python3 -c \"x = bytearray({(podman.Settings(_prefix).MemoryMb + 1024) * 1024L * 1024})\"";

    [Fact]
    public async Task a_command_that_kills_itself_is_not_said_to_be_out_of_memory()
    {
        var fresh = await Run("kill -9 $$");
        fresh.ExitCode.ShouldBe(137);
        fresh.End.ShouldBe(RunEnd.Exited);

        // After a real memory kill in the same container its count of them is not zero, and still a later 137 is the command's own.
        (await Run(OverTheLimit, seconds: 60)).End.ShouldBe(RunEnd.OutOfMemory);   // control
        var later = await Run("kill -9 $$");
        later.ExitCode.ShouldBe(137);
        later.End.ShouldBe(RunEnd.Exited);
    }

    [Fact]
    public async Task a_timed_out_command_that_ends_on_term_exits_124()
    {
        var result = await Run("sleep 3031", seconds: 2);
        result.End.ShouldBe(RunEnd.TimedOut);
        result.ExitCode.ShouldBe(124);
    }

    [Fact]
    public async Task a_timed_out_command_that_needed_kill_exits_137()
    {
        var result = await Run("trap '' TERM; sleep 3032", seconds: 2);
        result.End.ShouldBe(RunEnd.TimedOut);
        result.ExitCode.ShouldBe(137);
    }

    [Fact]
    public async Task a_command_whose_container_is_removed_while_it_runs_has_no_exit_code()
    {
        var id = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        var running = Run("sleep 3033", seconds: 30);
        await Task.Delay(TimeSpan.FromSeconds(1));
        (await Count("sleep 3033")).ShouldBe(1);   // control: it was running

        await podman.Docker.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true });

        var result = await running;
        result.End.ShouldBe(RunEnd.Lost);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("stopped")]
    [InlineData("removed, answering 500 on the way")]
    public async Task a_command_whose_container_ends_after_its_kill_is_read_has_no_exit_code(string ends)
    {
        // The race the row above loses only sometimes, held open: the engine has already answered 137 for the exec when
        // the container is removed (or stopped), and the runner has not yet decided what killed the command.
        var key = PodmanFixture.NewKey();
        var end = new EndContainerAfterKilledExit(podman, ends);
        var runner = await podman.StartRunnerAsync(_prefix, end, docker: end);
        end.Container = await runner.Containers.EnsureAsync(key, CancellationToken.None);

        var result = await PodmanFixture.Bash(runner, key, "kill -9 $$");

        end.Ended.ShouldBe(1);   // control: the exec answered 137, and only then did the container end
        result.End.ShouldBe(RunEnd.Lost);
    }

    [Fact]
    public async Task an_exit_code_is_returned_as_it_is_and_is_not_a_timeout()
    {
        var result = await Run("exit 137");
        result.ExitCode.ShouldBe(137);
        result.End.ShouldBe(RunEnd.Exited);
        (await Run("exit 124")).End.ShouldBe(RunEnd.Exited);
    }

    private Task<RunResult> Run(string command, int seconds = 30, CancellationToken ct = default) =>
        PodmanFixture.Bash(_runner, _key, command, seconds, ct: ct);

    /// <summary>How many processes in the workspace's container have exactly this command line.</summary>
    private async Task<int> Count(string commandLine)
    {
        var result = await Run($"pgrep -f '^{commandLine}$' | wc -l");
        result.ExitCode.ShouldBe(0, result.Stderr);
        return int.Parse(result.Stdout.Trim());
    }

    /// <summary>Waits, polling, for no process in the container to have this command line; fails at the deadline.</summary>
    private async Task GoneWithin(string commandLine, TimeSpan within)
    {
        var clock = Stopwatch.StartNew();
        while (await Count(commandLine) > 0)
        {
            clock.Elapsed.ShouldBeLessThan(within, $"{commandLine} outlived its group kill");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private sealed class SlowStart(TimeSpan delay) : IRunnerDelays
    {
        public Task BeforeContainerReadyAsync() => Task.Delay(delay);
        public Task BeforeSnapshotAsync() => Task.CompletedTask;
    }

    /// <summary>
    /// Ends the container once the runner has read the command's 137. Its engine is the real one, except that "answering
    /// 500" makes the next inspect of the container fail as Podman 5.7's does while a removal is under way.
    /// </summary>
    private sealed class EndContainerAfterKilledExit(PodmanFixture podman, string ends) : IRunnerDelays, IDockerClient
    {
        private readonly IDockerClient _inner = podman.Docker;
        private int _fail;
        public string Container { get; set; } = "";
        public int Ended { get; private set; }
        public Task BeforeContainerReadyAsync() => Task.CompletedTask;
        public Task BeforeSnapshotAsync() => Task.CompletedTask;

        public async Task AfterKilledExitAsync()
        {
            if (ends.StartsWith("removed", StringComparison.Ordinal))
                await _inner.Containers.RemoveContainerAsync(Container, new ContainerRemoveParameters { Force = true });
            else
                await _inner.Containers.StopContainerAsync(Container, new ContainerStopParameters { WaitBeforeKillSeconds = 0 });
            if (ends.Contains("500", StringComparison.Ordinal)) _fail = 1;
            Ended++;
        }

        private object? MidRemoval(MethodInfo method, object?[]? args) =>
            method.Name == nameof(IContainerOperations.InspectContainerAsync) && Interlocked.Exchange(ref _fail, 0) == 1
                ? Task.FromException<ContainerInspectResponse>(new DockerApiException(HttpStatusCode.InternalServerError,
                    "{\"cause\":\"no such container\",\"message\":\"no container with ID found in database: no such container\",\"response\":500}"))
                : null;

        public IContainerOperations Containers => field ??= StalledEngineTests.Stalling<IContainerOperations>.Wrap(_inner.Containers, () => [], MidRemoval);
        public ResolvedClientOptions Options => _inner.Options;
        public IExecOperations Exec => _inner.Exec;
        public IImageOperations Images => _inner.Images;
        public INetworkOperations Networks => _inner.Networks;
        public IVolumeOperations Volumes => _inner.Volumes;
        public ISecretsOperations Secrets => _inner.Secrets;
        public ISwarmOperations Swarm => _inner.Swarm;
        public ITasksOperations Tasks => _inner.Tasks;
        public ISystemOperations System => _inner.System;
        public IPluginOperations Plugin => _inner.Plugin;
        public IConfigOperations Configs => _inner.Configs;
        public IDistributionOperations Distribution => _inner.Distribution;
        public void Dispose() { }
    }
}
