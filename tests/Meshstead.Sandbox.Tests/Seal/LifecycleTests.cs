// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Diagnostics;
using System.Net.Http.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// One container per workspace on real rootless Podman: reuse (with the seal checked again), the idle reaper, orphans,
/// and the exclusive and preempt gates. The idle time passes on <see cref="ManualTimeProvider"/>, moved by the test, and
/// <see cref="WorkspaceContainers.ReapIdleAsync"/> is called directly, so nothing sleeps for minutes.
/// </summary>
[Collection("podman")]
public sealed class LifecycleTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();
    private readonly ManualTimeProvider _clock = new();
    private PodmanSandboxRunner _runner = null!;
    /// <summary>Folders a test wrote a profile into; deleted at the end.</summary>
    private readonly List<string> _folders = [];

    private TimeSpan PastIdle => TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1);

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix, time: _clock);

    /// <summary>
    /// The rows about a container that is not kept (removed when idle, replaced when stopped) were written on a room's key, which was such a
    /// container until Task 6. A room's machine is kept now, so these rows run on a runner with keeping off
    /// (<see cref="SandboxSettings.KeepStopped"/>), the one setting under which a room's container still takes that path. A room's kept
    /// machine has its own rows (RoomMachineTests).
    /// </summary>
    private async Task NotKeptAsync()
    {
        await _runner.Egress.DisposeAsync();
        _runner = await podman.StartRunnerAsync(_prefix, time: _clock, configure: s => s.KeepStopped = false);
    }
    public async ValueTask DisposeAsync()
    {
        await podman.RemoveAllAsync(_prefix);
        foreach (var folder in _folders) Directory.Delete(folder, recursive: true);
    }

    // ---- one container per workspace ------------------------------------------------------------------------

    /// <summary>A private container is reused too: the seal reads Podman's report of its seven capabilities as the seven.</summary>
    [Theory]
    [InlineData("shared")]
    [InlineData("private")]
    public async Task two_calls_in_one_workspace_use_one_container(string kind)
    {
        var key = PodmanFixture.NewKey(kind);
        var first = await Run(key, "cat /proc/self/cgroup; echo kept > /tmp/one");
        var second = await Run(key, "cat /proc/self/cgroup; cat /tmp/one");
        first.ExitCode.ShouldBe(0, first.Stderr);
        second.ExitCode.ShouldBe(0, second.Stderr);
        second.Stdout.ShouldBe(first.Stdout + "kept\n");
        (await ContainersOf(key)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task two_runs_in_one_workspace_at_once_share_one_container_and_both_finish()
    {
        var key = PodmanFixture.NewKey();   // brand new: no container yet, so all twenty race to make it
        var runs = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Run(key, "cat /etc/hostname")));
        foreach (var run in runs) run.ExitCode.ShouldBe(0, run.Stderr);
        runs.Select(r => r.Stdout).Distinct().ShouldHaveSingleItem();
        (await ContainersOf(key)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task two_workspaces_never_share_a_container_or_a_network_socket()
    {
        var other = PodmanFixture.NewKey();
        var a = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        var b = await _runner.Containers.EnsureAsync(other, CancellationToken.None);
        a.ShouldNotBe(b);
        foreach (var (id, key) in new[] { (a, _key), (b, other) })
        {
            var mounts = (await Inspect(id)).Mounts;
            mounts.Single(m => m.Destination == "/workspace").Name.ShouldBe(SandboxNames.WorkspaceVolume(_prefix, key));
            mounts.Single(m => m.Destination == "/run/meshstead").Source.ShouldBe(_runner.Egress.HostFolder(key));
        }
        _runner.Egress.HostFolder(_key).ShouldNotBe(_runner.Egress.HostFolder(other));
    }

    [Fact]
    public async Task state_from_one_workspace_is_never_visible_in_another()
    {
        var other = PodmanFixture.NewKey();
        (await Run(_key, "echo a > /workspace/a.txt; echo a > /tmp/a.txt; sleep 3021 >/dev/null 2>&1 &")).ExitCode.ShouldBe(0);

        (await Run(other, "test -e /workspace/a.txt")).ExitCode.ShouldBe(1);
        (await Run(other, "test -e /tmp/a.txt")).ExitCode.ShouldBe(1);
        (await Run(other, "pgrep -f '^sleep 3021$'")).ExitCode.ShouldBe(1);
        // Control: in A, all three are there.
        (await Run(_key, "test -e /workspace/a.txt")).ExitCode.ShouldBe(0);
        (await Run(_key, "test -e /tmp/a.txt")).ExitCode.ShouldBe(0);
        (await Run(_key, "pgrep -f '^sleep 3021$'")).ExitCode.ShouldBe(0);
    }

    // ---- the idle reaper ------------------------------------------------------------------------------------

    [Fact]
    public async Task a_process_left_running_cannot_outlive_the_idle_reaper()
    {
        await NotKeptAsync();
        (await Run(_key, "echo kept > /workspace/f.txt; nohup sleep 3022 >/dev/null 2>&1 &")).ExitCode.ShouldBe(0);
        (await Run(_key, "pgrep -f '^sleep 3022$'")).ExitCode.ShouldBe(0);   // control: it outlived its call

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        (await ContainersOf(_key)).ShouldBeEmpty();

        (await Run(_key, "pgrep -f '^sleep 3022$'")).ExitCode.ShouldBe(1);
        (await Run(_key, "cat /workspace/f.txt")).Stdout.ShouldBe("kept\n");
    }

    [Fact]
    public async Task a_container_reused_after_an_idle_restart_has_only_its_own_volume()
    {
        (await Run(_key, "echo kept > /workspace/w.txt; echo gone > /tmp/t.txt")).ExitCode.ShouldBe(0);
        var before = (await Inspect(await _runner.Containers.EnsureAsync(_key, CancellationToken.None))).Mounts.Single(m => m.Destination == "/workspace").Name;

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        // The socket goes with its container, and comes back with the next one.
        Directory.Exists(_runner.Egress.HostFolder(_key)).ShouldBeFalse("the network socket outlived its reaped container");

        (await Run(_key, "ls -A /tmp")).Stdout.ShouldBeEmpty();
        (await Run(_key, "cat /workspace/w.txt; " + NetworkProbe)).Stdout.ShouldBe("kept\n" + ReachedTheService);
        var mount = (await Inspect(await _runner.Containers.EnsureAsync(_key, CancellationToken.None))).Mounts.Single(m => m.Destination == "/workspace");
        mount.Name.ShouldBe(before);
        mount.Name.ShouldBe(SandboxNames.WorkspaceVolume(_prefix, _key));
    }

    [Fact]
    public async Task a_workspace_in_use_is_not_reaped()
    {
        var running = Run(_key, "sleep 4; echo done");
        await WaitForAsync(_key, "^sleep 4$");

        _clock.Advance(PastIdle);   // the command has now been in flight for longer than the idle time
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(0);
        var result = await running;
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("done\n");

        // Control: once it has ended and the idle time has passed, the same workspace is reaped.
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
    }

    [Fact]
    public async Task a_workspace_used_within_the_idle_time_is_not_reaped()
    {
        (await Run(_key, "true")).ExitCode.ShouldBe(0);
        _clock.Advance(PastIdle - TimeSpan.FromSeconds(2));
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(0);
        (await ContainersOf(_key)).ShouldHaveSingleItem();
        // Control: two seconds later it has been idle for longer than the idle time.
        _clock.Advance(TimeSpan.FromSeconds(2));
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
    }

    [Fact]
    public async Task a_running_helper_is_not_reaped_as_idle()
    {
        await NotKeptAsync();
        // A helper works for a workspace and carries its key: only its role keeps the idle reaper off it.
        var helper = await StartByHand(Labelled($"{_prefix}-helper-test",
            SealFlags.OwnerLabel, _prefix, SealFlags.RoleLabel, "helper", SealFlags.WorkspaceLabel, _key));
        (await Run(_key, "true")).ExitCode.ShouldBe(0);

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);   // control: the idle workspace went
        (await ContainersOf(_key)).ShouldBeEmpty();
        (await Inspect(helper)).State.Running.ShouldBeTrue();

        await _runner.Containers.ReapOrphansAsync(CancellationToken.None);
        (await Exists(helper)).ShouldBeFalse();
    }

    // ---- reuse re-checks the seal ---------------------------------------------------------------------------

    /// <summary>
    /// Containers made by hand with one flag changed, as an older build, another key's set or a hand edit would leave them,
    /// on the real engine: each is replaced at its next command. A shared key's rows and a private key's (whose expected
    /// shape is the other way round for the root, the user and no-new-privileges).
    /// </summary>
    [Theory]
    [InlineData("shared", "network")]
    [InlineData("shared", "privileged")]
    [InlineData("shared", "read-only root")]   // a room's root is writable on this image, whose system paths are root's
    [InlineData("scratch", "writable root")]
    [InlineData("shared", "user 0")]
    [InlineData("shared", "a second mount")]
    [InlineData("scratch", "stopped")]   // a room's machine is kept now (Task 6): a stopped one is woken, not replaced
    [InlineData("shared", "no seccomp profile")]
    [InlineData("shared", "an older profile")]
    [InlineData("shared", "the same file name in another folder")]
    [InlineData("shared", "the network folder writable")]
    [InlineData("shared", "another workspace's network folder")]
    [InlineData("scratch", "a network folder")]
    [InlineData("private", "no network folder")]
    [InlineData("private", "read-only root")]
    [InlineData("private", "user 10001")]
    [InlineData("private", "no-new-privileges")]
    [InlineData("private", "no KILL")]
    [InlineData("private", "the hostname bind writable")]
    [InlineData("private", "no seccomp profile")]
    public async Task a_container_whose_seal_was_changed_is_replaced_not_reused(string kind, string change)
    {
        var key = PodmanFixture.NewKey(kind);
        (await Run(key, "echo kept > kept.txt")).ExitCode.ShouldBe(0);
        var name = SandboxNames.Container(_prefix, key);
        var imagePath = (await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image)).Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal));

        // Control: the same container recreated by hand with exactly the seal flags is reused.
        await RemoveByHand(name);
        var sealedByHand = await StartByHand(_runner.Seal.For(key, imagePath, false, true));
        (await Run(key, "cat kept.txt")).Stdout.ShouldBe("kept\n");
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(sealedByHand);

        await RemoveByHand(name);
        var parameters = _runner.Seal.For(key, imagePath, false, true);
        Tamper(parameters, change);
        var tampered = await StartByHand(parameters);
        if (change == "stopped")
        {
            // Every flag still matches; only its state differs.
            await podman.Docker.Containers.KillContainerAsync(tampered, new ContainerKillParameters { Signal = "KILL" });
            await WaitUntilAsync(async () => !(await Inspect(tampered)).State.Running);
            _runner.Seal.Difference(await Inspect(tampered), key, false, true).ShouldBeNull();
        }
        else
        {
            _runner.Seal.Difference(await Inspect(tampered), key, false, true).ShouldNotBeNull("the hand-made change is not one the seal sees");
        }

        var run = await Run(key, "id -u; ls /sys/class/net; cat kept.txt");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("10001\nlo\nkept\n");
        (await Exists(tampered)).ShouldBeFalse();
        var replacement = (await ContainersOf(key)).ShouldHaveSingleItem();
        replacement.ID.ShouldNotBe(tampered);
        _runner.Seal.Difference(await Inspect(replacement.ID), key, false, true).ShouldBeNull();
    }

    private void Tamper(CreateContainerParameters p, string change)
    {
        switch (change)
        {
            case "the network folder writable": p.HostConfig.Mounts.Single(m => m.Target == "/run/meshstead").ReadOnly = false; break;
            case "another workspace's network folder":
                p.HostConfig.Mounts.Single(m => m.Target == "/run/meshstead").Source = _runner.Egress.HostFolder(PodmanFixture.NewKey());
                break;
            case "no network folder": p.HostConfig.Mounts = p.HostConfig.Mounts.Where(m => m.Target != "/run/meshstead").ToList(); break;
            case "a network folder":
                p.HostConfig.Mounts = [.. p.HostConfig.Mounts,
                    new Mount { Type = "bind", Source = _runner.Egress.HostFolder(PodmanFixture.NewKey()), Target = "/run/meshstead", ReadOnly = true }];
                break;
            case "network": p.HostConfig.NetworkMode = ""; break;   // the engine's default network
            case "privileged": p.HostConfig.Privileged = true; break;
            case "writable root": p.HostConfig.ReadonlyRootfs = false; break;
            case "user 0": p.User = "0:0"; break;
            case "read-only root": p.HostConfig.ReadonlyRootfs = true; break;
            case "user 10001": p.User = "10001:10001"; break;
            case "no-new-privileges": p.HostConfig.SecurityOpt = ["no-new-privileges", .. p.HostConfig.SecurityOpt]; break;
            case "no KILL": p.HostConfig.CapAdd = p.HostConfig.CapAdd.Where(c => c != "KILL").ToList(); break;
            case "the hostname bind writable":
                p.HostConfig.Mounts.Single(m => m.Target == "/etc/hostname").ReadOnly = false;
                break;
            case "a second mount":
                p.HostConfig.Mounts = [.. p.HostConfig.Mounts, new Mount { Type = "volume", Source = $"{_prefix}-extra", Target = "/extra" }];
                break;
            case "stopped": break;   // made with the seal flags, then stopped by hand
            // The upgrade case: a container made by the code before the profile.
            case "no seccomp profile": p.HostConfig.SecurityOpt = p.HostConfig.SecurityOpt.Where(o => !o.StartsWith("seccomp=", StringComparison.Ordinal)).ToList(); break;
            case "an older profile":
            {
                // Other bytes under their own hashed name: what a later change to the profile leaves behind.
                byte[] older = [.. SeccompProfile.Embedded.Bytes.Span, (byte)'\n'];
                p.HostConfig.SecurityOpt = ["no-new-privileges", "seccomp=" + WriteProfile(older, SeccompProfile.FileNameOf(older))];
                break;
            }
            case "the same file name in another folder":
                p.HostConfig.SecurityOpt =
                    ["no-new-privileges", "seccomp=" + WriteProfile(SeccompProfile.Embedded.Bytes.ToArray(), SeccompProfile.Embedded.FileName)];
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change), change, null);
        }
    }

    [Fact]
    public async Task a_busy_container_is_not_replaced_under_a_running_command()
    {
        await NotKeptAsync();
        // More than half the pids limit in use is what makes an idle container be replaced (the fork-bomb rule), but
        // here a command is in flight and owns those processes: a second command joins it and both finish.
        var limit = podman.Settings(_prefix).PidsLimit;
        var id = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        var busy = Run(_key, $"for i in $(seq {limit / 2 + 20}); do sleep 6 & done; wait; echo all", seconds: 60);
        await WaitForPidsAsync(id, limit / 2);

        var joined = await Run(_key, "echo joined");
        joined.ExitCode.ShouldBe(0, joined.Stderr);
        joined.Stdout.ShouldBe("joined\n");
        (await ContainersOf(_key)).ShouldHaveSingleItem().ID.ShouldBe(id);
        var result = await busy;
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("all\n");

        // Control: the same number of processes left behind with nothing in flight is replaced on the next call.
        (await Run(_key, $"for i in $(seq {limit / 2 + 20}); do nohup sleep 3026 >/dev/null 2>&1 & done")).ExitCode.ShouldBe(0);
        await WaitForPidsAsync(id, limit / 2);
        (await Run(_key, "true")).ExitCode.ShouldBe(0);
        (await ContainersOf(_key)).ShouldHaveSingleItem().ID.ShouldNotBe(id);
    }

    // ---- orphans and removals -------------------------------------------------------------------------------

    [Fact]
    public async Task orphans_are_reaped_when_the_service_starts()
    {
        var workspace = await StartByHand(Labelled($"{_prefix}-orphan-ws", SealFlags.OwnerLabel, _prefix, SealFlags.RoleLabel, "workspace"));
        var helper = await StartByHand(Labelled($"{_prefix}-orphan-helper", SealFlags.OwnerLabel, _prefix, SealFlags.RoleLabel, "helper"));
        var stopped = (await podman.Docker.Containers.CreateContainerAsync(
            Labelled($"{_prefix}-orphan-stopped", SealFlags.OwnerLabel, _prefix, SealFlags.RoleLabel, "workspace"))).ID;
        // Controls: one without the label and one of another install's prefix stay.
        var unlabelled = await StartByHand(Labelled($"{_prefix}-unlabelled"));
        var otherPrefix = podman.NewPrefix();
        var other = await StartByHand(Labelled($"{otherPrefix}-orphan-ws", SealFlags.OwnerLabel, otherPrefix, SealFlags.RoleLabel, "workspace"));

        // The service as it is deployed: its start reaps them before it serves.
        await using (await podman.StartHostAsync(_prefix))
        {
            foreach (var id in new[] { workspace, helper, stopped }) (await Exists(id)).ShouldBeFalse();
            (await Inspect(unlabelled)).State.Running.ShouldBeTrue();
            (await Inspect(other)).State.Running.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task a_container_removed_behind_our_back_is_recreated()
    {
        (await Run(_key, "echo kept > kept.txt")).ExitCode.ShouldBe(0);
        var id = (await ContainersOf(_key)).ShouldHaveSingleItem().ID;
        await podman.Docker.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true });

        var run = await Run(_key, "cat kept.txt");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("kept\n");
        (await ContainersOf(_key)).ShouldHaveSingleItem().ID.ShouldNotBe(id);
    }

    // ---- exclusive and preempt ------------------------------------------------------------------------------

    [Fact]
    public async Task a_waiting_exclusive_holds_new_commands_out()
    {
        using var stop = new CancellationTokenSource();
        var id = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        var long_ = Run(_key, "sleep 3024", seconds: 60, ct: stop.Token);
        await WaitForAsync(_key, "^sleep 3024$");

        Task<RunResult> newer = null;
        var clock = Stopwatch.StartNew();
        TimeSpan waited = default;
        long startedDuringWork = -1;
        var exclusive = _runner.Containers.ExclusiveAsync(_key, TimeSpan.FromSeconds(2), async quiet =>
        {
            waited = clock.Elapsed;
            await Task.Delay(TimeSpan.FromSeconds(1));
            startedDuringWork = await ExecByHand(id, "test -e /tmp/newer");
            return quiet;
        }, CancellationToken.None);
        // Started while the exclusive is waiting for the long command.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        exclusive.IsCompleted.ShouldBeFalse();
        newer = Run(_key, "touch /tmp/newer; echo ran");

        var quiet = await exclusive;
        quiet.ShouldBeFalse("the long command was still running");
        waited.ShouldBeGreaterThan(TimeSpan.FromSeconds(1.8));
        waited.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        startedDuringWork.ShouldBe(1, "a command held out started while the exclusive work ran");

        // Control: the held command starts once the work has returned.
        var result = await newer.WaitAsync(TimeSpan.FromSeconds(20));
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("ran\n");
        (await ExecByHand(id, "test -e /tmp/newer")).ShouldBe(0);

        stop.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => long_);
    }

    [Fact]
    public async Task an_exclusive_over_a_quiet_workspace_does_not_wait()
    {
        (await Run(_key, "true")).ExitCode.ShouldBe(0);
        var clock = Stopwatch.StartNew();
        var quiet = await _runner.Containers.ExclusiveAsync(_key, TimeSpan.FromSeconds(5), q => Task.FromResult(q), CancellationToken.None);
        quiet.ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task preempt_ends_the_commands_in_flight_at_once()
    {
        var inFlight = Run(_key, "sleep 3023", seconds: 300);
        await WaitForAsync(_key, "^sleep 3023$");   // control: it is running

        var clock = Stopwatch.StartNew();
        TimeSpan reached = default;
        IList<ContainerListResponse> during = null;
        await _runner.Containers.PreemptAsync(_key, async () =>
        {
            reached = clock.Elapsed;
            during = await ContainersOf(_key);
            return 0;
        }, CancellationToken.None);
        reached.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        during.ShouldBeEmpty("the work ran while the workspace's container still existed");

        var result = await inFlight.WaitAsync(TimeSpan.FromSeconds(15));
        result.ExitCode.ShouldNotBe(0);
        (await Run(_key, "pgrep -f '^sleep 3023$'")).ExitCode.ShouldBe(1);
    }

    [Fact]
    public async Task a_reap_and_a_new_call_at_the_same_moment_do_not_collide()
    {
        (await Run(_key, "true")).ExitCode.ShouldBe(0);
        for (var i = 0; i < 50; i++)
        {
            // Every other attempt starts the reap first; the other starts the call first. The gap between them grows
            // from 0 to about 100 ms, so some reaps land while the call checks the container, some just after it
            // has been ensured and before the command runs, and some while it runs.
            _clock.Advance(PastIdle);
            var gap = TimeSpan.FromMilliseconds(i / 2 * 4);
            Task<int> reap;
            Task<RunResult> run;
            if (i % 2 == 0)
            {
                reap = _runner.Containers.ReapIdleAsync(CancellationToken.None);
                await Task.Delay(gap);
                run = Run(_key, "echo ok");
            }
            else
            {
                run = Run(_key, "echo ok");
                await Task.Delay(gap);
                reap = _runner.Containers.ReapIdleAsync(CancellationToken.None);
            }
            await reap;
            var result = await run;
            result.ExitCode.ShouldBe(0, $"attempt {i}: {result.Stderr}");
            result.Stdout.ShouldBe("ok\n", $"attempt {i}");
        }
    }

    // ---- the reaper's interval, a restart, and a preempt racing a command -------------------------------------

    [Fact]
    public async Task the_idle_reaper_reaps_an_idle_workspace_every_thirty_seconds()
    {
        await NotKeptAsync();
        // The reaper's own clock fires its timer; the runner's clock says how long the workspace has been idle.
        var ticks = new Api.ManualTime();
        var reaper = new IdleReaper(_runner, ticks, NullLogger<IdleReaper>.Instance);
        await reaper.StartAsync(CancellationToken.None);
        try
        {
            (await Run(_key, "true")).ExitCode.ShouldBe(0);
            _clock.Advance(PastIdle);
            // Control: idle, but the reaper's 30 s have not come round, so the container is still there.
            ticks.Advance(TimeSpan.FromSeconds(29));
            await Task.Delay(TimeSpan.FromSeconds(1));
            (await ContainersOf(_key)).ShouldHaveSingleItem();

            ticks.Advance(TimeSpan.FromSeconds(1));
            await WaitUntilAsync(async () => (await ContainersOf(_key)).Count == 0);
        }
        finally
        {
            await reaper.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>The restart uses the same network folder, whose start sweep deletes every key's folder: the socket still answers after it.</summary>
    [Fact]
    public async Task a_workspace_used_again_after_the_service_restarts_has_only_its_own_volume()
    {
        (await Run(_key, "echo kept > /workspace/w.txt; echo gone > /tmp/t.txt")).ExitCode.ShouldBe(0);
        (await Run(_key, "cat /tmp/t.txt")).Stdout.ShouldBe("gone\n");   // control: /tmp holds it before the restart

        await using var host = await podman.StartHostAsync(_prefix, egressFolder: Path.GetDirectoryName(_runner.Egress.HostFolder(_key)));
        var response = await PodmanFixture.Client(host).PostAsJsonAsync($"/v1/workspaces/{_key}/runs",
            new RunRequest("ls -A /tmp; cat /workspace/w.txt; " + NetworkProbe, null, 30));
        var result = await response.Content.ReadFromJsonAsync<RunResult>();
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("kept\n" + ReachedTheService);
        var mount = (await Inspect((await ContainersOf(_key)).ShouldHaveSingleItem().ID)).Mounts.Single(m => m.Destination == "/workspace");
        mount.Name.ShouldBe(SandboxNames.WorkspaceVolume(_prefix, _key));
    }

    /// <summary>
    /// A person's machine is kept across a restart: the start's sweep deletes the key's folder, which the running machine still
    /// binds, and the start pass stops it; its next command starts it again with a socket of the new start.
    /// </summary>
    [Fact]
    public async Task a_container_that_outlived_the_services_start_is_stopped_and_wakes_with_its_socket()
    {
        var key = PodmanFixture.NewPrivateKey();
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var before = (await ContainersOf(key)).ShouldHaveSingleItem().ID;

        var restarted = await podman.StartRunnerAsync(_prefix, time: _clock, configure: s => s.EgressDirectory = Path.GetDirectoryName(_runner.Egress.HostFolder(key)));
        (await ExecByHand(before, NetworkProbe + " | grep -q ' 503 '")).ShouldBe(0, "control: the old container has lost its socket");
        await restarted.Containers.ReapOrphansAsync(CancellationToken.None);
        (await Inspect(before)).State.Running.ShouldBeFalse("the start pass left the machine running without its socket");
        // Another key's socket, made by the new start: the check is this key's socket, not any.
        (await PodmanFixture.Bash(restarted, PodmanFixture.NewPrivateKey(), "true")).ExitCode.ShouldBe(0);

        var run = await PodmanFixture.Bash(restarted, key, NetworkProbe);
        run.Stdout.ShouldBe(ReachedTheService, run.Stderr);
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(before);
    }

    /// <summary>
    /// A room's container that outlived the start (its removal failed) is never used without its socket: it is replaced at its
    /// next command, since this start made no socket for its key.
    /// </summary>
    [Fact]
    public async Task a_room_container_that_outlived_the_services_start_is_replaced_not_used_without_its_socket()
    {
        (await Run(_key, "true")).ExitCode.ShouldBe(0);
        var before = (await ContainersOf(_key)).ShouldHaveSingleItem().ID;

        var restarted = await podman.StartRunnerAsync(_prefix, time: _clock, configure: s => s.EgressDirectory = Path.GetDirectoryName(_runner.Egress.HostFolder(_key)));
        (await ExecByHand(before, NetworkProbe + " | grep -q ' 503 '")).ShouldBe(0, "control: the old container has lost its socket");
        (await PodmanFixture.Bash(restarted, PodmanFixture.NewKey(), "true")).ExitCode.ShouldBe(0);

        var run = await PodmanFixture.Bash(restarted, _key, NetworkProbe);
        run.Stdout.ShouldBe(ReachedTheService, run.Stderr);
        (await ContainersOf(_key)).ShouldHaveSingleItem().ID.ShouldNotBe(before);
    }

    [Fact]
    public async Task a_killed_forwarder_ends_the_container_and_the_next_command_gets_a_new_one()
    {
        await NotKeptAsync();
        (await Run(_key, "echo kept > kept.txt")).ExitCode.ShouldBe(0);
        var before = (await ContainersOf(_key)).ShouldHaveSingleItem().ID;
        // In a shared workspace the forwarder is the agent's own uid's: a command can end it, and ends its own container.
        await Run(_key, "pkill -x meshstead-egres; sleep 30", seconds: 60);
        await WaitUntilAsync(async () => (await ContainersOf(_key)).SingleOrDefault() is not { State: "running" });

        var run = await Run(_key, "cat kept.txt; " + NetworkProbe);
        run.Stdout.ShouldBe("kept\n" + ReachedTheService, run.Stderr);
        (await ContainersOf(_key)).ShouldHaveSingleItem().ID.ShouldNotBe(before);
    }

    /// <summary>
    /// Asks the forwarder for a tunnel and prints the first line of the answer. The tests' sandbox service has no core
    /// behind it, so <see cref="ReachedTheService"/> means the request went forwarder, socket, service; the forwarder's
    /// own 503 means the socket was not there.
    /// </summary>
    private const string NetworkProbe = "exec 3<>/dev/tcp/127.0.0.1/3128 && printf 'CONNECT a.test:443 HTTP/1.1\\r\\n\\r\\n' >&3 && head -n 1 <&3";
    private const string ReachedTheService = "HTTP/1.1 502 Bad Gateway\r\n";

    [Fact]
    public async Task a_preempt_never_works_beside_a_container_made_by_a_command_already_on_its_way()
    {
        // The command passes the hold check before the preempt is called, and reaches the key's lock only after the
        // preempt has removed the container and let the lock go.
        var pause = new PauseBeforeLock();
        var runner = await podman.StartRunnerAsync(_prefix, pause, time: _clock);
        await runner.Containers.EnsureAsync(_key, CancellationToken.None);
        pause.Arm();
        var command = PodmanFixture.Bash(runner, _key, "echo ran");
        await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        IList<ContainerListResponse> during = null;
        await runner.Containers.PreemptAsync(_key, async () =>
        {
            pause.Release();
            await Task.Delay(TimeSpan.FromSeconds(2));
            during = await ContainersOf(_key);
            return 0;
        }, CancellationToken.None);
        during.ShouldBeEmpty("a container was made while the preempt's work ran");

        // Control: the command was held, not lost; it runs once the preempt has returned.
        var result = await command.WaitAsync(TimeSpan.FromSeconds(30));
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("ran\n");
    }

    /// <summary>Once armed, holds the next command between its hold check and the key's lock until released.</summary>
    private sealed class PauseBeforeLock : IRunnerDelays
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public void Release() => _gate.TrySetResult();
        public Task BeforeContainerReadyAsync() => Task.CompletedTask;
        public Task BeforeSnapshotAsync() => Task.CompletedTask;

        public Task BeforeWorkspaceLockAsync()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return Task.CompletedTask;
            Reached.TrySetResult();
            return _gate.Task;
        }
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    /// <summary>Writes a profile into a fresh <c>mstest-</c> temp folder of its own, and returns its path.</summary>
    private string WriteProfile(byte[] bytes, string name)
    {
        var folder = Path.Join(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        _folders.Add(folder);
        var path = Path.Join(folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("The condition did not become true within 10 s.");
    }

    private Task<RunResult> Run(string key, string command, int seconds = 30, CancellationToken ct = default) =>
        PodmanFixture.Bash(_runner, key, command, seconds, ct: ct);

    /// <summary>What the engine itself lists under the workspace's container name, running or not.</summary>
    private async Task<IList<ContainerListResponse>> ContainersOf(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).ToList();
    }

    private Task<ContainerInspectResponse> Inspect(string id) => podman.Docker.Containers.InspectContainerAsync(id);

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

    private static CreateContainerParameters Labelled(string name, params string[] labels)
    {
        var map = new Dictionary<string, string>();
        for (var i = 0; i < labels.Length; i += 2) map[labels[i]] = labels[i + 1];
        return new CreateContainerParameters
        {
            Name = name,
            Image = PodmanFixture.Image,
            Cmd = ["tail", "-f", "/dev/null"],
            Labels = map,
            HostConfig = new HostConfig { NetworkMode = "none", Init = true },
        };
    }

    private async Task<string> StartByHand(CreateContainerParameters parameters)
    {
        var created = await podman.Docker.Containers.CreateContainerAsync(parameters);
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        return created.ID;
    }

    private async Task RemoveByHand(string name) =>
        await podman.Docker.Containers.RemoveContainerAsync(name, new ContainerRemoveParameters { Force = true });

    /// <summary>Runs a command in the container through the engine, not the runner (so no gate holds it), and returns its exit code.</summary>
    private async Task<long> ExecByHand(string id, string command)
    {
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = SealFlags.User,
            Cmd = ["bash", "--noprofile", "--norc", "-c", command],
        });
        using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters()))
            await stream.ReadOutputToEndAsync(CancellationToken.None);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var inspect = await podman.Docker.Exec.InspectContainerExecAsync(exec.ID);
            if (!inspect.Running) return inspect.ExitCode ?? -1;
            await Task.Delay(50);
        }
        throw new TimeoutException("The exec did not end.");
    }

    /// <summary>Waits until a process matching the pattern runs in the workspace's container (looked for through the engine).</summary>
    private async Task WaitForAsync(string key, string pattern)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            // The call that starts the process may still be making the container.
            if ((await ContainersOf(key)).SingleOrDefault() is { State: "running" } container
                && await ExecByHand(container.ID, $"pgrep -f '{pattern}'") == 0)
                return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"No process matching {pattern} started.");
    }

    private async Task WaitForPidsAsync(string id, int over)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var stats = new LastStats();
            await podman.Docker.Containers.GetContainerStatsAsync(id, new ContainerStatsParameters { Stream = false, OneShot = true }, stats);
            if ((long)(stats.Value?.PidsStats?.Current ?? 0) > over) return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"The container never used more than {over} pids.");
    }

    private sealed class LastStats : IProgress<ContainerStatsResponse>
    {
        public ContainerStatsResponse Value { get; private set; }
        public void Report(ContainerStatsResponse value) => Value = value;
    }
}
