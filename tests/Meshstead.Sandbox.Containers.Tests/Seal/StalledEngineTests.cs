using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Docker.DotNet;
using Docker.DotNet.Handler.Abstractions;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// An engine that stops answering mid-run must not hold a request past its deadline (the budget, plus the 10 s
/// backstop once a command may have started) or past the core's cancellation. Real Podman makes the container; the
/// named engine calls then never answer, as a stalled socket would, until their token is cancelled.
/// </summary>
[Collection("podman")]
public sealed class StalledEngineTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();

    /// <summary>
    /// Most rows on <see cref="_key"/> (a room's) are about a container that is not kept: removed, not stopped. Until Task 6 a room's was
    /// such a container; now a room's machine is kept, so those rows' runners turn keeping off (<see cref="SandboxSettings.KeepStopped"/>),
    /// the one setting under which that removal path still serves a room. The kept machine's own rows use a person's key and keep it on.
    /// </summary>
    private static void NotKept(SandboxSettings s) => s.KeepStopped = false;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    /// <summary>Far past every bound the runner may take: a hang fails the test instead of stalling the suite.</summary>
    private static readonly TimeSpan Hung = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task a_stalled_exec_create_ends_at_the_budget()
    {
        var runner = await Runner(nameof(IExecOperations.CreateContainerExecAsync));
        var clock = Stopwatch.StartNew();
        var result = await PodmanFixture.Bash(runner, _key, "echo never", seconds: 3).WaitAsync(Hung);
        result.TimedOut.ShouldBeTrue();
        result.End.ShouldBe(RunEnd.NotStarted);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(6));   // nothing started: the budget, not the backstop
    }

    [Fact]
    public async Task a_stalled_exec_start_ends_by_the_backstop()
    {
        var runner = await Runner(nameof(IExecOperations.StartContainerExecAsync));
        var clock = Stopwatch.StartNew();
        var result = await PodmanFixture.Bash(runner, _key, "echo never", seconds: 3).WaitAsync(Hung);
        result.TimedOut.ShouldBeTrue();
        result.End.ShouldBe(RunEnd.Unanswered);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3 + 10 + 3));
    }

    [Fact]
    public async Task a_request_abandoned_while_the_engine_stalls_still_returns()
    {
        var runner = await Runner(nameof(IExecOperations.StartContainerExecAsync));
        using var abandon = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var clock = Stopwatch.StartNew();
        await Should.ThrowAsync<OperationCanceledException>(() =>
            PodmanFixture.Bash(runner, _key, "echo never", seconds: 300, ct: abandon.Token).WaitAsync(Hung));
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1 + 10 + 3));
    }

    [Fact]
    public async Task a_stalled_remove_does_not_hold_the_backstop()
    {
        var runner = await Runner(nameof(IExecOperations.StartContainerExecAsync), nameof(IContainerOperations.RemoveContainerAsync));
        var clock = Stopwatch.StartNew();
        var result = await PodmanFixture.Bash(runner, _key, "echo never", seconds: 2).WaitAsync(Hung);
        result.TimedOut.ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2 + 10 + 10 + 3));   // budget, backstop, the removal's own bound
    }

    // ---- a stuck command and the other commands in its workspace --------------------------------------------
    //
    // The fallback removals (exec start unanswered; a stream that outlives the backstop; an abandoned command whose
    // stream does not end within the grace) are reached here by a stalled engine. With a real engine the stream ends
    // when the exec's own process does, which GNU timeout and the group kill make sure of.

    /// <summary>The ways a command gets stuck, each reaching one fallback removal.</summary>
    public static TheoryData<string> Stuck => ["start stalls", "start stalls, abandoned", "stream hangs", "stream hangs, abandoned"];

    [Theory]
    [MemberData(nameof(Stuck))]
    public async Task a_stuck_command_does_not_end_the_other_commands(string stuck)
    {
        var (runner, docker, id) = await UnarmedRunner();
        var sibling = PodmanFixture.Bash(runner, _key, "sleep 25; echo done", seconds: 60);
        await WaitForAsync(id, "^sleep 25$");   // its exec has started: the stall below does not reach it

        await RunStuck(runner, docker, stuck);
        var result = await sibling.WaitAsync(Hung);
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("done\n");
        (await InspectAsync(id)).State!.Running.ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(Stuck))]
    public async Task a_stuck_command_with_no_other_command_still_removes_the_container(string stuck)
    {
        // Control for the test above: alone, the fallback removal happens where Task 3 put it.
        var (runner, docker, id) = await UnarmedRunner();
        await RunStuck(runner, docker, stuck);
        await GoneAsync(id);
    }

    private async Task RunStuck(ContainerSandboxRunner runner, StallingDocker docker, string stuck)
    {
        docker.Stall([stuck.StartsWith("start", StringComparison.Ordinal) ? nameof(IExecOperations.StartContainerExecAsync) : HangStream]);
        if (stuck.EndsWith("abandoned", StringComparison.Ordinal))
        {
            using var abandon = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Should.ThrowAsync<OperationCanceledException>(() =>
                PodmanFixture.Bash(runner, _key, "sleep 3045", seconds: 300, ct: abandon.Token).WaitAsync(Hung));
        }
        else
        {
            (await PodmanFixture.Bash(runner, _key, "sleep 3045", seconds: 2).WaitAsync(Hung)).TimedOut.ShouldBeTrue();
        }
    }

    /// <summary>A runner whose container exists and whose engine stalls nothing until the test arms it.</summary>
    private async Task<(ContainerSandboxRunner, StallingDocker, string)> UnarmedRunner()
    {
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, configure: NotKept);
        return (runner, docker, await runner.Machines.EnsureAsync(_key, CancellationToken.None));
    }

    private async Task WaitForAsync(string id, string pattern)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new Docker.DotNet.Models.ContainerExecCreateParameters
            {
                AttachStdout = true, AttachStderr = true, User = SealFlags.User, Cmd = ["pgrep", "-f", pattern],
            });
            using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new Docker.DotNet.Models.ContainerExecStartParameters()))
                await stream.ReadOutputToEndAsync(CancellationToken.None);
            await Task.Delay(100);
            if ((await podman.Docker.Exec.InspectContainerExecAsync(exec.ID)).ExitCode == 0) return;
        }
        throw new TimeoutException($"No process matching {pattern} started.");
    }

    // ---- one removal that fails does not stop the others ----------------------------------------------------

    [Fact]
    public async Task one_container_that_cannot_be_removed_does_not_stop_the_idle_reap_of_the_others()
    {
        var clock = new ManualTimeProvider();
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, time: clock, configure: NotKept);
        var (faultedKey, stalledKey, removableKey) = (PodmanFixture.NewKey(), PodmanFixture.NewKey(), PodmanFixture.NewKey());
        var faulted = await runner.Machines.EnsureAsync(faultedKey, CancellationToken.None);
        var stalled = await runner.Machines.EnsureAsync(stalledKey, CancellationToken.None);
        var removable = await runner.Machines.EnsureAsync(removableKey, CancellationToken.None);
        docker.FaultRemove(faulted);
        docker.StallRemove(stalled);

        clock.Advance(TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1));
        var reaped = await runner.Machines.ReapIdleAsync(CancellationToken.None).WaitAsync(Hung);
        reaped.ShouldBe(1, "only the confirmed removal counts");
        (await Exists(removable)).ShouldBeFalse();   // control: the one the engine removes goes, and its socket with it
        Directory.Exists(runner.Placement.HostFolder(removableKey)).ShouldBeFalse();
        (await Exists(faulted)).ShouldBeTrue();
        (await Exists(stalled)).ShouldBeTrue();
        // A container that may still run keeps its socket.
        foreach (var key in new[] { faultedKey, stalledKey })
        {
            File.Exists(runner.Egress.SocketPath(key)).ShouldBeTrue(key);
            runner.Egress.IsListening(key).ShouldBeTrue(key);
        }
    }

    /// <summary>
    /// A machine's sleep (the agent-machine plan, Task 2 row 10): its socket is closed, and its memory released, only once inspect
    /// confirms it stopped. A stop the engine does not answer, and one it answers without stopping, leave both; the next pass tries again.
    /// </summary>
    [Theory]
    [InlineData("unanswered")]
    [InlineData("answered, not done")]
    public async Task a_stop_the_engine_does_not_confirm_keeps_the_socket(string stop)
    {
        var clock = new ManualTimeProvider();
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, time: clock);
        var key = PodmanFixture.NewPrivateKey();
        var id = await runner.Machines.EnsureAsync(key, CancellationToken.None);
        if (stop == "unanswered") docker.StallStop(id);
        else docker.IgnoreStop(id);

        clock.Advance(TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1));
        (await runner.Machines.ReapIdleAsync(CancellationToken.None).WaitAsync(Hung)).ShouldBe(0);
        (await podman.Docker.Containers.InspectContainerAsync(id)).State!.Running.ShouldBeTrue();
        File.Exists(runner.Egress.SocketPath(key)).ShouldBeTrue("the socket was closed while its machine still ran");
        runner.Egress.IsListening(key).ShouldBeTrue();
        runner.Machines.Admission.ReservedBytes.ShouldBe(runner.Seal.MemoryBytes, "the memory was released while its machine still ran");
        // It still answers through its socket.
        (await PodmanFixture.Bash(runner, key, "exec 3<>/dev/tcp/127.0.0.1/3128 && printf 'CONNECT a.test:443 HTTP/1.1\\r\\n\\r\\n' >&3 && head -n 1 <&3"))
            .Stdout.ShouldBe("HTTP/1.1 502 Bad Gateway\r\n");

        // Control: with the stop let through, the next pass puts it to sleep and closes the socket.
        docker.ClearStopFaults();
        clock.Advance(TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1));
        (await runner.Machines.ReapIdleAsync(CancellationToken.None).WaitAsync(Hung)).ShouldBe(1);
        (await podman.Docker.Containers.InspectContainerAsync(id)).State!.Running.ShouldBeFalse();
        Directory.Exists(runner.Placement.HostFolder(key)).ShouldBeFalse();
        runner.Egress.IsListening(key).ShouldBeFalse();
        runner.Machines.Admission.ReservedBytes.ShouldBe(0);
    }

    /// <summary>
    /// A restore of a kept machine runs only once inspect confirms the machine stopped: nothing may write the volume while it does.
    /// A stop the engine does not answer, or answers without stopping, fails the restore plainly and changes nothing.
    /// </summary>
    [Theory]
    [InlineData("unanswered")]
    [InlineData("answered, not done")]
    public async Task a_restore_whose_machine_does_not_confirm_its_stop_changes_nothing(string stop)
    {
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        var key = PodmanFixture.NewPrivateKey();
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        (await PodmanFixture.Bash(runner, key, "echo a > f")).ExitCode.ShouldBe(0);
        (await runner.RunAsync(new RunSpec(key, ["bash", "-lc", "echo b > f"], null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, x),
            CancellationToken.None)).Checkpoint.ShouldBe(CheckpointState.Created);
        var id = await runner.Machines.EnsureAsync(key, CancellationToken.None);
        if (stop == "unanswered") docker.StallStop(id);
        else docker.IgnoreStop(id);

        var ex = await Should.ThrowAsync<CheckpointFailedException>(() => runner.RestoreAsync(key, x, CancellationToken.None).WaitAsync(Hung));
        ex.Message.ShouldBe(Checkpoints.NothingRestored);
        (await podman.Docker.Containers.InspectContainerAsync(id)).State!.Running.ShouldBeTrue();
        runner.Machines.Admission.ReservedBytes.ShouldBe(runner.Seal.MemoryBytes);
        docker.ClearStopFaults();
        (await PodmanFixture.Bash(runner, key, "cat f")).Stdout.ShouldBe("b\n", "the restore ran beside a machine that still ran");

        // Control: with the stop let through, the same restore puts the file back, in the same machine.
        (await runner.RestoreAsync(key, x, CancellationToken.None)).ShouldBeTrue();
        (await PodmanFixture.Bash(runner, key, "cat f")).Stdout.ShouldBe("a\n");
        (await runner.Machines.EnsureAsync(key, CancellationToken.None)).ShouldBe(id);
    }

    /// <summary>A kept machine the start pass could not confirm stopped still runs, so its memory is counted.</summary>
    [Fact]
    public async Task a_kept_machine_the_start_could_not_stop_is_counted()
    {
        var first = await podman.StartRunnerAsync(_prefix);
        var key = PodmanFixture.NewPrivateKey();
        var id = await first.Machines.EnsureAsync(key, CancellationToken.None);
        var docker = new StallingDocker(podman.Docker);
        docker.IgnoreStop(id);
        // A restart of the same service: the same network folder, so the machine's bind still matches the seal.
        var restarted = await podman.StartRunnerAsync(_prefix, docker: docker,
            configure: s => s.EgressDirectory = Path.GetDirectoryName(first.Placement.HostFolder(key))!);
        restarted.Machines.Admission.ReservedBytes.ShouldBe(0, "control: nothing counted before the start pass");

        await restarted.Machines.ReapOrphansAsync(CancellationToken.None).WaitAsync(Hung);
        (await podman.Docker.Containers.InspectContainerAsync(id)).State!.Running.ShouldBeTrue();
        restarted.Machines.Admission.ReservedBytes.ShouldBe(restarted.Seal.MemoryBytes, "a running machine was not counted");
        (await podman.Docker.Containers.InspectContainerAsync(id)).ID.ShouldBe(id, "control: the start kept it");
    }

    /// <summary>One container the engine fails to inspect (Podman answers 500 in the middle of a removal) does not stop the pass.</summary>
    [Fact]
    public async Task a_failed_inspect_skips_one_machine_and_not_the_pass()
    {
        var clock = new ManualTimeProvider();
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, time: clock);
        var idle = TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1);
        var asleep = PodmanFixture.NewPrivateKey();
        var asleepId = await runner.Machines.EnsureAsync(asleep, CancellationToken.None);
        clock.Advance(idle);
        (await runner.Machines.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        var awake = PodmanFixture.NewPrivateKey();
        var awakeId = await runner.Machines.EnsureAsync(awake, CancellationToken.None);
        docker.FaultInspect(asleepId);

        clock.Advance(idle);
        (await runner.Machines.ReapIdleAsync(CancellationToken.None).WaitAsync(Hung)).ShouldBe(1);
        (await podman.Docker.Containers.InspectContainerAsync(awakeId)).State!.Running.ShouldBeFalse("the other machine was not put to sleep");
    }

    /// <summary>The last resort for a stuck command, alone in a person's kept machine, stops the machine: what is installed stays.</summary>
    [Fact]
    public async Task a_stuck_command_alone_in_a_kept_machine_stops_it_and_keeps_its_layer()
    {
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        var key = PodmanFixture.NewPrivateKey();
        (await PodmanFixture.Bash(runner, key, "sudo -n touch /usr/local/kept && echo done")).Stdout.ShouldBe("done\n");
        var id = await runner.Machines.EnsureAsync(key, CancellationToken.None);

        docker.Stall([nameof(IExecOperations.StartContainerExecAsync)]);
        (await PodmanFixture.Bash(runner, key, "sleep 3045", seconds: 2).WaitAsync(Hung)).TimedOut.ShouldBeTrue();
        docker.Unstall();
        var after = await podman.Docker.Containers.InspectContainerAsync(id);
        after.State!.Running.ShouldBeFalse("the stuck command's machine still runs");

        (await PodmanFixture.Bash(runner, key, "test -f /usr/local/kept && echo kept")).Stdout.ShouldBe("kept\n");
        (await runner.Machines.EnsureAsync(key, CancellationToken.None)).ShouldBe(id);
    }

    [Fact]
    public async Task an_orphan_that_cannot_be_removed_does_not_stop_the_service_starting()
    {
        var bad = await StartOrphanAsync($"{_prefix}-orphan-bad");
        var good = await StartOrphanAsync($"{_prefix}-orphan-good");
        var docker = new StallingDocker(podman.Docker);
        docker.FaultRemove(bad);

        await using var host = await podman.StartHostAsync(_prefix,
            b => b.Services.Replace(ServiceDescriptor.Singleton<IDockerClient>(docker)));
        (await host.Server.CreateClient().GetAsync("/health")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Exists(good)).ShouldBeFalse();   // control: the other orphan was removed
        (await Exists(bad)).ShouldBeTrue();
    }

    private async Task<string> StartOrphanAsync(string name)
    {
        var created = await podman.Docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = name,
            Image = PodmanFixture.Image,
            Cmd = ["tail", "-f", "/dev/null"],
            Labels = new Dictionary<string, string> { [SealFlags.OwnerLabel] = _prefix, [SealFlags.RoleLabel] = SealFlags.WorkspaceRole },
            HostConfig = new HostConfig { NetworkMode = "none", Init = true },
        });
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        return created.ID;
    }

    private async Task<bool> Exists(string id)
    {
        try
        {
            await podman.Docker.Containers.InspectContainerAsync(id);
            return true;
        }
        catch (DockerContainerNotFoundException)
        {
            return false;
        }
    }

    // ---- a removal the engine carries out but reports as failed ---------------------------------------------
    //
    // Podman 5.7 on Ubuntu 26.04 removes the last container on the default (bridge) network, then answers 500
    // ("rootless netns: kill network process: permission denied": AppArmor's pasta profile refuses SIGTERM from the
    // podman profile). The container is gone; only the network clean-up failed. The fault below does the same.

    [Fact]
    public async Task a_removal_the_engine_carries_out_but_reports_as_failed_counts_as_done()
    {
        var clock = new ManualTimeProvider();
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, time: clock, configure: NotKept);

        // Replacing a container that is not reused (here: stopped).
        var stopped = await runner.Machines.EnsureAsync(_key, CancellationToken.None);
        docker.ErrorAfterRemove(stopped);
        await podman.Docker.Containers.KillContainerAsync(stopped, new ContainerKillParameters { Signal = "KILL" });
        await WaitUntilStoppedAsync(stopped);
        var run = await PodmanFixture.Bash(runner, _key, "echo ran").WaitAsync(Hung);
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("ran\n");
        (await Exists(stopped)).ShouldBeFalse();

        // A preempt runs its work: the container is confirmed gone.
        var preempted = await runner.Machines.EnsureAsync(_key, CancellationToken.None);
        docker.ErrorAfterRemove(preempted);
        var ran = false;
        await runner.Machines.PreemptAsync(_key, () => { ran = true; return Task.FromResult(0); }, CancellationToken.None).WaitAsync(Hung);
        ran.ShouldBeTrue();
        (await Exists(preempted)).ShouldBeFalse();

        // An idle reap counts it.
        var idle = await runner.Machines.EnsureAsync(_key, CancellationToken.None);
        docker.ErrorAfterRemove(idle);
        clock.Advance(TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1));
        (await runner.Machines.ReapIdleAsync(CancellationToken.None).WaitAsync(Hung)).ShouldBe(1);
        (await Exists(idle)).ShouldBeFalse();
    }

    /// <summary>
    /// The socket is listening before the engine is asked to create the container that binds its folder: the forwarder may
    /// dial it as soon as the container starts. Podman would make a missing folder itself at create, so only the order shows.
    /// Not a floor: on Podman the order guards no identity or privilege (the socket made after the create lands in the same
    /// folder the container binds). It keeps the code right for an engine that refuses a missing bind source.
    /// </summary>
    [Fact]
    public async Task a_workspaces_socket_is_listening_before_its_container_is_created()
    {
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        var seen = new List<(string Name, bool Listening)>();
        docker.BeforeCreate = p =>
        {
            if (p.Labels is { } labels && labels.TryGetValue(SealFlags.RoleLabel, out var role) && role == SealFlags.WorkspaceRole)
                lock (seen) seen.Add((p.Name ?? "", File.Exists(runner.Egress.SocketPath(_key)) && runner.Egress.IsListening(_key)));
        };
        (await PodmanFixture.Bash(runner, _key, "true")).ExitCode.ShouldBe(0);
        seen.ShouldBe([(SandboxNames.Container(_prefix, _key), true)]);
    }

    [Fact]
    public async Task a_removal_the_engine_reports_as_failed_and_did_not_carry_out_still_fails()
    {
        // Control for the test above: an error from a container that is still there is not taken as done.
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        var id = await runner.Machines.EnsureAsync(_key, CancellationToken.None);
        docker.FaultRemove(id);
        var ran = false;
        await Should.ThrowAsync<DockerApiException>(() =>
            runner.Machines.PreemptAsync(_key, () => { ran = true; return Task.FromResult(0); }, CancellationToken.None).WaitAsync(Hung));
        ran.ShouldBeFalse();
        (await Exists(id)).ShouldBeTrue();

        // Deleting the workspace fails the same way, and its socket stays with the container that would not go.
        await Should.ThrowAsync<DockerApiException>(() => runner.DeleteWorkspaceAsync(_key, CancellationToken.None).WaitAsync(Hung));
        File.Exists(runner.Egress.SocketPath(_key)).ShouldBeTrue("the socket was closed while its container could still run");
        // Control: once the container goes, the delete takes the socket and its folder with it.
        docker.ClearRemoveFaults();
        await runner.DeleteWorkspaceAsync(_key, CancellationToken.None).WaitAsync(Hung);
        (await Exists(id)).ShouldBeFalse();
        Directory.Exists(runner.Placement.HostFolder(_key)).ShouldBeFalse();
        runner.Egress.IsListening(_key).ShouldBeFalse();
    }

    private async Task WaitUntilStoppedAsync(string id)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if ((await InspectAsync(id)).State?.Running != true) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("The container did not stop.");
    }

    /// <summary>
    /// The test's own inspect, retried only on a transport error (<see cref="HttpRequestException"/>, 3 tries, 250 ms apart). The
    /// socket-activated Podman service exits after 5 s idle; a request that arrives as it exits is dropped with no response (Docker.DotNet
    /// opens a new socket per request, so this is not a reused connection). It lands on the "stream hangs" rows, whose probe comes about
    /// 5 s after the runner's remove. Such an error says nothing about the container. Each one is written to the test output with its
    /// inner exception, which the assertion's message leaves out. An answer from the engine (the container, or not found) is never retried.
    /// </summary>
    private async Task<ContainerInspectResponse> InspectAsync(string id)
    {
        const int tries = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await podman.Docker.Containers.InspectContainerAsync(id);
            }
            catch (HttpRequestException e)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"inspect {id}: transport error, try {attempt} of {tries}: {e.GetType().Name}: {e.Message}; inner: {e.InnerException}");
                if (attempt == tries) throw;
                await Task.Delay(250);
            }
        }
    }

    /// <summary>
    /// The container is gone: the engine answers not found. A container that is still there is an answer too (the inspect succeeds), so
    /// it fails the assertion; a transport error on every try fails it as well.
    /// </summary>
    private async Task GoneAsync(string id) => await Should.ThrowAsync<DockerContainerNotFoundException>(() => InspectAsync(id));

    [Fact]
    public async Task a_preempt_whose_remove_stalls_does_not_run_its_work()
    {
        // A restore must never run while the old container could still write the volume.
        var runner = await Runner(nameof(IContainerOperations.RemoveContainerAsync));
        var ran = false;
        var clock = Stopwatch.StartNew();
        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            runner.Machines.PreemptAsync(_key, () => { ran = true; return Task.FromResult(0); }, CancellationToken.None).WaitAsync(Hung));
        ran.ShouldBeFalse();
        ex.Message.ShouldContain("could not be removed");
        clock.Elapsed.ShouldBeLessThan(PodmanBackend.RemoveTimeout + TimeSpan.FromSeconds(5));
        // The failed preempt holds nothing out afterwards.
        (await PodmanFixture.Bash(runner, _key, "echo ran", seconds: 10).WaitAsync(Hung)).Stdout.ShouldBe("ran\n");
    }

    [Fact]
    public async Task the_same_runner_without_a_stall_preempts()
    {
        // Control: the stalling wrapper, with nothing stalled, removes the container and runs the work.
        var runner = await Runner();
        var ran = false;
        await runner.Machines.PreemptAsync(_key, () => { ran = true; return Task.FromResult(0); }, CancellationToken.None).WaitAsync(Hung);
        ran.ShouldBeTrue();
    }

    [Fact]
    public async Task the_same_runner_without_a_stall_runs()
    {
        // Control: the stalling wrapper, with nothing stalled, is a working engine.
        var runner = await Runner();
        (await PodmanFixture.Bash(runner, _key, "echo ran", seconds: 10)).Stdout.ShouldBe("ran\n");
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("unanswered")]
    public async Task a_restore_whose_container_cannot_be_removed_fails_plainly_and_changes_nothing(string removal)
    {
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, configure: NotKept);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        (await PodmanFixture.Bash(runner, _key, "echo a > f")).ExitCode.ShouldBe(0);
        var change = await runner.RunAsync(new RunSpec(_key, ["bash", "-lc", "echo b > f"], null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, x),
            CancellationToken.None);
        change.Checkpoint.ShouldBe(CheckpointState.Created);
        var id = await runner.Machines.EnsureAsync(_key, CancellationToken.None);
        if (removal == "refused") docker.FaultRemove(id);
        else docker.StallRemove(id);

        var ex = await Should.ThrowAsync<CheckpointFailedException>(() => runner.RestoreAsync(_key, x, CancellationToken.None).WaitAsync(Hung));
        ex.Message.ShouldBe(Checkpoints.NothingRestored);
        ex.InnerException.ShouldBeNull();
        (await PodmanFixture.Bash(runner, _key, "cat f")).Stdout.ShouldBe("b\n");
        // No "before undo" copy was written: there is none to restore.
        docker.ClearRemoveFaults();
        (await runner.RestoreAsync(_key, CheckpointId.BeforeUndoOf(x), CancellationToken.None)).ShouldBeFalse();

        // Control: with the removal let through, the same restore puts the file back.
        (await runner.RestoreAsync(_key, x, CancellationToken.None)).ShouldBeTrue();
        (await PodmanFixture.Bash(runner, _key, "cat f")).Stdout.ShouldBe("a\n");
    }

    [Fact]
    public async Task a_restore_abandoned_while_its_container_is_being_removed_changes_nothing()
    {
        // The core gives up while the preempt is removing the container. The removal goes on (it is cleanup, with its
        // own bound), and the restore must still stop before its first step.
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, configure: NotKept);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        (await PodmanFixture.Bash(runner, _key, "echo a > f")).ExitCode.ShouldBe(0);
        (await runner.RunAsync(new RunSpec(_key, ["bash", "-lc", "echo b > f"], null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, x),
            CancellationToken.None)).Checkpoint.ShouldBe(CheckpointState.Created);
        var id = await runner.Machines.EnsureAsync(_key, CancellationToken.None);
        using var gaveUp = new CancellationTokenSource();
        docker.SlowRemove(id, TimeSpan.FromSeconds(3), gaveUp.Cancel);

        await Should.ThrowAsync<OperationCanceledException>(() => runner.RestoreAsync(_key, x, gaveUp.Token).WaitAsync(Hung));
        // Control: it was abandoned inside the preempt, which did remove the container.
        gaveUp.IsCancellationRequested.ShouldBeTrue();
        await Should.ThrowAsync<DockerContainerNotFoundException>(() => podman.Docker.Containers.InspectContainerAsync(id));

        docker.ClearRemoveFaults();
        (await PodmanFixture.Bash(runner, _key, "cat f")).Stdout.ShouldBe("b\n");
        (await runner.RestoreAsync(_key, CheckpointId.BeforeUndoOf(x), CancellationToken.None)).ShouldBeFalse("a before-undo copy was written");
        // Control: not abandoned, the same restore goes through.
        (await runner.RestoreAsync(_key, x, CancellationToken.None)).ShouldBeTrue();
        (await PodmanFixture.Bash(runner, _key, "cat f")).Stdout.ShouldBe("a\n");
    }

    /// <summary>
    /// The grant of a person's own workspace's folders holds the key's lock, and the agent there (who has sudo) can make it hang. An
    /// engine whose answer never comes, whatever the token says, holds the key only for the grant's own bound: the machine is handed out
    /// about <see cref="PodmanBackend.RemoveTimeout"/> later, and the next command runs.
    /// </summary>
    [Fact]
    public async Task a_grant_that_never_answers_holds_the_key_for_its_bound_only()
    {
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        var key = PodmanFixture.NewPrivateKey();
        runner.SetMachineFlag(key, false);
        docker.StallGrant();
        var clock = Stopwatch.StartNew();
        await runner.Machines.EnsureAsync(key, CancellationToken.None).WaitAsync(Hung);
        clock.Elapsed.ShouldBeLessThan(PodmanBackend.RemoveTimeout + TimeSpan.FromSeconds(10));
        clock.Elapsed.ShouldBeGreaterThanOrEqualTo(PodmanBackend.RemoveTimeout - TimeSpan.FromSeconds(1), "control: the grant was stalled");
        (await PodmanFixture.Bash(runner, key, "echo ok").WaitAsync(Hung)).Stdout.ShouldBe("ok\n");
    }

    /// <summary>A runner whose engine never answers the named calls; it is armed only after the container exists.</summary>
    private async Task<ContainerSandboxRunner> Runner(params string[] stalled)
    {
        var docker = new StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, configure: NotKept);
        await runner.Machines.EnsureAsync(_key, CancellationToken.None);
        docker.Stall(stalled);
        return runner;
    }

    /// <summary>
    /// An engine wrapper with a fault for every failure the suite names: stalled calls, engine errors, and requests dropped at the
    /// transport (<see cref="HttpRequestException"/>), as the socket-activated engine drops one that arrives as it exits after its idle
    /// timeout. Shared with <see cref="TransportDropTests"/>.
    /// </summary>
    internal sealed class StallingDocker : IDockerClient
    {
        private readonly IDockerClient inner;
        private readonly HashSet<string> _stalled = [];
        private readonly IExecOperations _exec;
        private readonly IContainerOperations _containers;

        public StallingDocker(IDockerClient inner)
        {
            this.inner = inner;
            _exec = Stalling<IExecOperations>.Wrap(inner.Exec, Stalled, GrantFault);
            _containers = Stalling<IContainerOperations>.Wrap(inner.Containers, Stalled, RemoveFault);
        }

        private readonly HashSet<string> _faultRemove = [];
        private readonly HashSet<string> _stallRemove = [];
        private readonly HashSet<string> _errorAfterRemove = [];

        /// <summary>Removing this container (by id) removes it, then answers 500 as Podman 5.7 does when its network clean-up is refused.</summary>
        public void ErrorAfterRemove(string id) { lock (_stalled) _errorAfterRemove.Add(id); }

        private async Task RemoveThenFail(MethodInfo method, object?[] args)
        {
            await (Task)method.Invoke(inner.Containers, args)!;
            throw new DockerApiException(HttpStatusCode.InternalServerError,
                "{\"cause\":\"permission denied\",\"message\":\"cleaning up container: removing container network: rootless netns: kill network process: permission denied\"}");
        }

        /// <summary>Removing this container (by id) fails with an engine error.</summary>
        public void FaultRemove(string id) { lock (_stalled) _faultRemove.Add(id); }

        public void ClearRemoveFaults() { lock (_stalled) { _faultRemove.Clear(); _stallRemove.Clear(); _slowRemove.Clear(); } }

        private readonly Dictionary<string, (TimeSpan Delay, Action Reached)> _slowRemove = [];

        /// <summary>Removing this container (by id) first calls <paramref name="reached"/>, waits <paramref name="delay"/>, then removes it.</summary>
        public void SlowRemove(string id, TimeSpan delay, Action reached) { lock (_stalled) _slowRemove[id] = (delay, reached); }

        private async Task SlowThenRemove(MethodInfo method, object?[] args, TimeSpan delay, Action reached)
        {
            reached();
            await Task.Delay(delay);
            await (Task)method.Invoke(inner.Containers, args)!;
        }

        /// <summary>Removing this container (by id) never answers until its token is cancelled.</summary>
        public void StallRemove(string id) { lock (_stalled) _stallRemove.Add(id); }

        private readonly HashSet<string> _stallStop = [];
        private readonly HashSet<string> _ignoreStop = [];

        /// <summary>Stopping this container (by id) never answers until its token is cancelled.</summary>
        public void StallStop(string id) { lock (_stalled) _stallStop.Add(id); }

        /// <summary>Stopping this container (by id) answers as done, and does nothing.</summary>
        public void IgnoreStop(string id) { lock (_stalled) _ignoreStop.Add(id); }

        public void ClearStopFaults() { lock (_stalled) { _stallStop.Clear(); _ignoreStop.Clear(); } }

        private readonly HashSet<string> _faultInspect = [];

        /// <summary>Inspecting this container (by id or name) fails with an engine error, as Podman's 500 for one mid-removal.</summary>
        public void FaultInspect(string id) { lock (_stalled) _faultInspect.Add(id); }

        // ---- requests dropped at the transport (HttpRequestException), as one the idle engine drops as it exits ----------------

        private readonly Dictionary<string, int> _dropInspectTransport = [];
        private readonly Dictionary<string, int> _dropRemoveTransport = [];
        private readonly HashSet<string> _dropRemoveAnswer = [];
        private readonly Dictionary<string, int> _inspectAttempts = [];
        private readonly Dictionary<string, int> _removeAttempts = [];
        private int _execInspectDrops;
        private int _execInspectDropped;
        private int _execInspectAttempts;
        private bool _execInspectDown;
        private bool _faultExecInspect;

        private static HttpRequestException DroppedAtTransport() =>
            new("Connection refused", new SocketException((int)SocketError.ConnectionRefused));

        /// <summary>Inspecting this container (by id or name) is dropped at the transport, as a request lost as the idle engine exits, the first n times.</summary>
        public void DropInspectTransport(string id, int times = 1) { lock (_stalled) _dropInspectTransport[id] = times; }

        /// <summary>Removing this container (by id) is dropped at the transport, as a request lost as the idle engine exits, the first n times.</summary>
        public void DropRemoveTransport(string id, int times = 1) { lock (_stalled) _dropRemoveTransport[id] = times; }

        /// <summary>Removing this container (by id) carries it out, then drops the answer at the transport, as a request the engine did but its caller never saw.</summary>
        public void DropRemoveAnswer(string id) { lock (_stalled) _dropRemoveAnswer.Add(id); }

        /// <summary>The exec's exit-code inspect is dropped at the transport once, as a request lost as the idle engine exits.</summary>
        public void DropExecInspectTransport(int times = 1) { lock (_stalled) _execInspectDrops = times; }

        /// <summary>The exec's exit-code inspect is dropped at the transport on every call.</summary>
        public void DropExecInspects() { lock (_stalled) _execInspectDown = true; }

        /// <summary>The exec's exit-code inspect fails with an engine error.</summary>
        public void FaultExecInspect() { lock (_stalled) _faultExecInspect = true; }

        public int InspectAttempts(string id) { lock (_stalled) return _inspectAttempts.GetValueOrDefault(id); }
        public int RemoveAttempts(string id) { lock (_stalled) return _removeAttempts.GetValueOrDefault(id); }
        public int ExecInspectDrops { get { lock (_stalled) return _execInspectDropped; } }
        public int ExecInspectAttempts { get { lock (_stalled) return _execInspectAttempts; } }

        private async Task RemoveThenDropAnswer(MethodInfo method, object?[] args)
        {
            await (Task)method.Invoke(inner.Containers, args)!;
            throw DroppedAtTransport();
        }

        private bool _stallGrant;
        private readonly HashSet<string> _grantExecs = [];

        /// <summary>
        /// The start of the exec that gives a person's own workspace its folders (<see cref="SealFlags.AgentDirsCommand"/>) never answers, and
        /// does not honour its token either: an engine client that does not end a hijacked stream when asked.
        /// </summary>
        public void StallGrant() { lock (_stalled) _stallGrant = true; }

        private object? GrantFault(MethodInfo method, object?[]? args)
        {
            if (method.Name == nameof(IExecOperations.InspectContainerExecAsync))
            {
                lock (_stalled)
                {
                    _execInspectAttempts++;
                    if (_execInspectDown || _execInspectDrops > 0)
                    {
                        _execInspectDrops = Math.Max(0, _execInspectDrops - 1);
                        _execInspectDropped++;
                        return Task.FromException<ContainerExecInspectResponse>(DroppedAtTransport());
                    }
                    if (_faultExecInspect)
                        return Task.FromException<ContainerExecInspectResponse>(new DockerApiException(HttpStatusCode.InternalServerError, "fault"));
                }
                return null;
            }
            lock (_stalled)
                if (!_stallGrant) return null;
            if (method.Name == nameof(IExecOperations.CreateContainerExecAsync) && args?[1] is ContainerExecCreateParameters { Cmd: [SealFlags.AgentDirsCommand] })
                return RecordGrant((Task<ContainerExecCreateResponse>)method.Invoke(inner.Exec, args)!);
            if (method.Name == nameof(IExecOperations.StartContainerExecAsync) && args?[0] is string exec)
                lock (_stalled)
                    if (_grantExecs.Contains(exec)) return new TaskCompletionSource<MultiplexedStream>().Task;
            return null;
        }

        private async Task<ContainerExecCreateResponse> RecordGrant(Task<ContainerExecCreateResponse> created)
        {
            var response = await created;
            lock (_stalled) _grantExecs.Add(response.ID);
            return response;
        }

        /// <summary>Stalls nothing any more.</summary>
        public void Unstall() { lock (_stalled) _stalled.Clear(); }

        /// <summary>Called with every create's parameters before the engine sees them.</summary>
        public Action<CreateContainerParameters>? BeforeCreate { get; set; }

        private object? RemoveFault(MethodInfo method, object?[]? args)
        {
            if (method.Name == nameof(IContainerOperations.CreateContainerAsync) && args?[0] is CreateContainerParameters create)
            {
                BeforeCreate?.Invoke(create);
                return null;
            }
            if (method.Name == nameof(IContainerOperations.InspectContainerAsync) && args?[0] is string inspected)
            {
                lock (_stalled)
                {
                    _inspectAttempts[inspected] = _inspectAttempts.GetValueOrDefault(inspected) + 1;
                    if (_dropInspectTransport.TryGetValue(inspected, out var left) && left > 0)
                    {
                        _dropInspectTransport[inspected] = left - 1;
                        return Task.FromException<ContainerInspectResponse>(DroppedAtTransport());
                    }
                    if (_faultInspect.Contains(inspected))
                        return Task.FromException<ContainerInspectResponse>(new DockerApiException(HttpStatusCode.InternalServerError, "fault"));
                }
                return null;
            }
            if (method.Name == nameof(IContainerOperations.StopContainerAsync) && args?[0] is string stopped)
            {
                var token = args.OfType<CancellationToken>().LastOrDefault();
                lock (_stalled)
                {
                    if (_stallStop.Contains(stopped)) return NeverStops(token);
                    if (_ignoreStop.Contains(stopped)) return Task.FromResult(true);
                }
                return null;
            }
            if (method.Name != nameof(IContainerOperations.RemoveContainerAsync) || args?[0] is not string id) return null;
            var ct = args.OfType<CancellationToken>().LastOrDefault();
            lock (_stalled)
            {
                _removeAttempts[id] = _removeAttempts.GetValueOrDefault(id) + 1;
                if (_dropRemoveTransport.TryGetValue(id, out var left) && left > 0)
                {
                    _dropRemoveTransport[id] = left - 1;
                    return Task.FromException(DroppedAtTransport());
                }
                if (_dropRemoveAnswer.Contains(id)) return RemoveThenDropAnswer(method, args);
                if (_faultRemove.Contains(id)) return Task.FromException(new DockerApiException(HttpStatusCode.InternalServerError, "fault"));
                if (_stallRemove.Contains(id)) return Task.Delay(Timeout.Infinite, ct);
                if (_errorAfterRemove.Contains(id)) return RemoveThenFail(method, args);
                if (_slowRemove.TryGetValue(id, out var slow)) return SlowThenRemove(method, args, slow.Delay, slow.Reached);
            }
            return null;
        }

        private static async Task<bool> NeverStops(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        }

        private HashSet<string> Stalled() { lock (_stalled) return [.. _stalled]; }

        public void Stall(IEnumerable<string> methods) { lock (_stalled) _stalled.UnionWith(methods); }

        public ResolvedClientOptions Options => inner.Options;
        public IContainerOperations Containers => _containers;
        public IExecOperations Exec => _exec;
        public IImageOperations Images => inner.Images;
        public INetworkOperations Networks => inner.Networks;
        public IVolumeOperations Volumes => inner.Volumes;
        public ISecretsOperations Secrets => inner.Secrets;
        public ISwarmOperations Swarm => inner.Swarm;
        public ITasksOperations Tasks => inner.Tasks;
        public ISystemOperations System => inner.System;
        public IPluginOperations Plugin => inner.Plugin;
        public IConfigOperations Configs => inner.Configs;
        public IDistributionOperations Distribution => inner.Distribution;
        public void Dispose() { }
    }

    /// <summary>Forwards every call, except that a stalled method returns a task that ends only when its token is cancelled.</summary>
    public class Stalling<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private Func<HashSet<string>> _stalled = null!;
        private Func<MethodInfo, object?[]?, object?>? _intercept;

        /// <param name="intercept">Answers a call in place of the engine when it returns non-null.</param>
        public static T Wrap(T inner, Func<HashSet<string>> stalled, Func<MethodInfo, object?[]?, object?>? intercept = null)
        {
            var proxy = Create<T, Stalling<T>>();
            var self = (Stalling<T>)(object)proxy;
            self._inner = inner;
            self._stalled = stalled;
            self._intercept = intercept;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (_intercept?.Invoke(method!, args) is { } answer) return answer;
            if (method!.Name == nameof(IExecOperations.StartContainerExecAsync) && _stalled().Contains(HangStream))
                return HangAsync((Task<MultiplexedStream>)method.Invoke(_inner, args)!);
            if (!_stalled().Contains(method.Name)) return method.Invoke(_inner, args);
            var ct = args!.OfType<CancellationToken>().LastOrDefault();
            var type = method.ReturnType;
            if (type == typeof(Task)) return Never(ct);
            return typeof(Stalling<T>).GetMethod(nameof(NeverOf), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, [ct]);
        }

        private static async Task Never(CancellationToken ct) => await Task.Delay(Timeout.Infinite, ct);

        /// <summary>The exec really starts; the stream handed back never ends until it is disposed.</summary>
        private static async Task<MultiplexedStream> HangAsync(Task<MultiplexedStream> started) =>
            new(new HungStream(await started), multiplexed: true);

        private static async Task<TResult> NeverOf<TResult>(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>Stalled-set entry: the exec's output stream is replaced by one that never ends.</summary>
    private const string HangStream = "hang the exec's stream";

    /// <summary>Reads wait until it is disposed, then see the end; writes are dropped. Disposing it disposes the real stream.</summary>
    private sealed class HungStream(MultiplexedStream real) : Stream
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            await _disposed.Task.WaitAsync(ct);
            return 0;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            new(ReadAsync([], 0, 0, ct));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.CompletedTask;

        protected override void Dispose(bool disposing)
        {
            if (disposing && _disposed.TrySetResult()) real.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }
}
