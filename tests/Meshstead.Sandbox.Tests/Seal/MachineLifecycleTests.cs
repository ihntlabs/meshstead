// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Handler.Abstractions;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Meshstead.Sandbox.Tests.Egress;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// A person's own workspace machine (<c>p-</c>) sleeps and wakes (the agent-machine plan, Task 2), on real rootless Podman: idle,
/// it is stopped, not removed, and its next command starts it again with its writable layer (what <c>sudo dpkg -i</c> put there),
/// its flags and a new network socket. The idle time passes on <see cref="ManualTimeProvider"/>, moved by the test, and
/// <see cref="WorkspaceContainers.ReapIdleAsync"/> is called directly. The core is a stand-in (<see cref="FakeCore"/>) that
/// accepts tunnels, so a CONNECT through a machine's forwarder reaching it is a working socket.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class MachineLifecycleTests(PodmanFixture podman) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private readonly string _prefix = podman.NewPrefix();
    private readonly ManualTimeProvider _clock = new();
    private readonly List<string> _images = [];
    private FakeCore _core;
    private PodmanSandboxRunner _runner;

    private TimeSpan PastIdle => TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1);

    public async ValueTask InitializeAsync()
    {
        _core = await FakeCore.StartAsync();
        // Plain http is refused unanswered; a tunnel is accepted, so a CONNECT through the socket gets the service's 200.
        _core.Answer = line => line.Contains(" HTTP ", StringComparison.Ordinal) ? null : "OK\n";
        _runner = await RunnerAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await podman.RemoveAllAsync(_prefix);
        foreach (var image in _images)
            try { await podman.Docker.Images.DeleteImageAsync(image, new ImageDeleteParameters { Force = true }); }
            catch (DockerApiException) { }
        await _core.DisposeAsync();
    }

    // ---- 1. sleep and wake -----------------------------------------------------------------------------------

    [Fact]
    public async Task an_idle_machine_sleeps_and_wakes_with_its_install()
    {
        var key = PodmanFixture.NewPrivateKey();
        await InstallKeptAsync(key);
        var id = (await ContainersOf(key)).ShouldHaveSingleItem().ID;

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        var asleep = await Inspect(id);
        asleep.State.Running.ShouldBeFalse("the idle machine was not stopped");
        asleep.State.Status.ShouldBe("exited");
        Directory.Exists(_runner.Egress.HostFolder(key)).ShouldBeFalse("a sleeping machine kept its network socket");
        Reserved().ShouldBe(0, "a sleeping machine still holds its memory");

        var run = await Run(key, "dpkg -s kept >/dev/null && kept && echo ok");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("kept-ran\nok\n");
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(id);
        Reserved().ShouldBe(_runner.Seal.MemoryBytes);

        // Control: with KeepStopped off, the same idle machine is removed, as before.
        var oldPrefix = podman.NewPrefix();
        var old = await podman.StartRunnerAsync(oldPrefix, time: _clock, configure: s => s.KeepStopped = false);
        var other = PodmanFixture.NewPrivateKey();
        (await PodmanFixture.Bash(old, other, "true")).ExitCode.ShouldBe(0);
        _clock.Advance(PastIdle);
        (await old.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        (await ContainersOf(other, oldPrefix)).ShouldBeEmpty();
        await podman.RemoveAllAsync(oldPrefix);
    }

    // ---- 2. the same flags -----------------------------------------------------------------------------------

    [Fact]
    public async Task a_woken_machine_has_the_same_flags()
    {
        var key = PodmanFixture.NewPrivateKey();
        (await Tunnel(key)).ShouldBe(Established);
        var id = (await ContainersOf(key)).ShouldHaveSingleItem().ID;
        var before = await Inspect(id);

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        (await Inspect(id)).State.Running.ShouldBeFalse();

        _core.Preambles.Clear();
        (await Tunnel(key)).ShouldBe(Established, "the woken machine's forwarder did not reach the core");
        Preambles().ShouldContain($"{key} CONNECT probe.test 443");
        var after = await Inspect(id);
        after.ID.ShouldBe(id);
        after.State.StartedAt.ShouldNotBe(before.State.StartedAt, "control: it was started again");
        _runner.Seal.Difference(after, key, false, true).ShouldBeNull();
        Mounts(after).ShouldBe(Mounts(before));
        after.Config.User.ShouldBe(before.Config.User);
        after.Config.User.ShouldBe(SealFlags.PrivateContainerUser);
        after.HostConfig.Memory.ShouldBe(before.HostConfig.Memory);
        after.HostConfig.PidsLimit.ShouldBe(before.HostConfig.PidsLimit);
    }

    // ---- 3. an old seal or image -----------------------------------------------------------------------------

    [Fact]
    public async Task a_sleeping_machine_under_an_old_seal_or_image_is_replaced()
    {
        // (a) A second host on the same prefix with another /tmp size: the sleeping machine's seal is old.
        var key = PodmanFixture.NewPrivateKey();
        (await Run(key, "echo kept > /workspace/kept.txt")).ExitCode.ShouldBe(0);
        var old = (await ContainersOf(key)).ShouldHaveSingleItem().ID;
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);

        var resized = await RunnerAsync(s => s.TmpfsMb = 256);
        var run = await PodmanFixture.Bash(resized, key, "cat /workspace/kept.txt");
        run.Stdout.ShouldBe("kept\n", run.Stderr);
        var replacement = (await ContainersOf(key)).ShouldHaveSingleItem();
        replacement.ID.ShouldNotBe(old);
        resized.Seal.Difference(await Inspect(replacement.ID), key, false, true).ShouldBeNull();

        // (b) The image's tag moved to a child image (one LABEL more): the same name, a new id.
        var repository = $"localhost/{_prefix}-image";
        var tag = repository + ":a";
        _images.Add(tag);
        await podman.Docker.Images.TagImageAsync(PodmanFixture.Image, new ImageTagParameters { RepositoryName = repository, Tag = "a" });
        var retagged = await RunnerAsync(s => s.Image = tag);
        var imageKey = PodmanFixture.NewPrivateKey();
        (await PodmanFixture.Bash(retagged, imageKey, "true")).ExitCode.ShouldBe(0);
        var first = (await ContainersOf(imageKey)).ShouldHaveSingleItem().ID;
        _clock.Advance(PastIdle);
        await retagged.Containers.ReapIdleAsync(CancellationToken.None);
        (await Inspect(first)).State.Running.ShouldBeFalse();

        var before = (await podman.Docker.Images.InspectImageAsync(tag)).ID;
        await BuildChildAsync(tag, PodmanFixture.Image);
        (await podman.Docker.Images.InspectImageAsync(tag)).ID.ShouldNotBe(before, "control: the tag names a new image");

        var woken = await PodmanFixture.Bash(retagged, imageKey, "echo ok");
        woken.Stdout.ShouldBe("ok\n", woken.Stderr);
        var renewed = (await ContainersOf(imageKey)).ShouldHaveSingleItem();
        renewed.ID.ShouldNotBe(first, "a machine made from the old image was started again");
        (await Inspect(renewed.ID)).Image.ShouldBe((await podman.Docker.Images.InspectImageAsync(tag)).ID);
    }

    // ---- 4. a restart ----------------------------------------------------------------------------------------

    [Fact]
    public async Task a_restart_stops_and_keeps_matching_machines_and_removes_the_rest()
    {
        var path = await ImagePathAsync();
        var sleeping = PodmanFixture.NewPrivateKey();
        (await Run(sleeping, "true")).ExitCode.ShouldBe(0);
        var sleepingId = (await ContainersOf(sleeping)).ShouldHaveSingleItem().ID;
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);

        var running = PodmanFixture.NewPrivateKey();
        (await Run(running, "true")).ExitCode.ShouldBe(0);
        var runningId = (await ContainersOf(running)).ShouldHaveSingleItem().ID;

        // Made with the seal's flags and never started.
        var createdOnly = PodmanFixture.NewPrivateKey();
        await _runner.Egress.EnsureAsync(createdOnly, CancellationToken.None);
        var createdId = (await _runner.Seal.Profile.CreateContainerAsync(podman.Docker, _runner.Seal.For(createdOnly, path, false, true), CancellationToken.None)).ID;
        // The seal's flags without the workspace label: no key to keep it for.
        var unlabelled = PodmanFixture.NewPrivateKey();
        await _runner.Egress.EnsureAsync(unlabelled, CancellationToken.None);
        var unlabelledParameters = _runner.Seal.For(unlabelled, path, false, true);
        unlabelledParameters.Labels.Remove(SealFlags.WorkspaceLabel);
        var unlabelledId = (await _runner.Seal.Profile.CreateContainerAsync(podman.Docker, unlabelledParameters, CancellationToken.None)).ID;
        await podman.Docker.Containers.StartContainerAsync(unlabelledId, new ContainerStartParameters());
        // A kept key's machine, asleep, made under another /tmp size: an old seal.
        var mismatched = PodmanFixture.NewPrivateKey();
        await _runner.Egress.EnsureAsync(mismatched, CancellationToken.None);
        var mismatchedParameters = _runner.Seal.For(mismatched, path, false, true);
        mismatchedParameters.HostConfig.Tmpfs["/tmp"] = "size=" + (300 * MiB);
        var mismatchedId = (await _runner.Seal.Profile.CreateContainerAsync(podman.Docker, mismatchedParameters, CancellationToken.None)).ID;
        await podman.Docker.Containers.StartContainerAsync(mismatchedId, new ContainerStartParameters());
        await podman.Docker.Containers.StopContainerAsync(mismatchedId, new ContainerStopParameters { WaitBeforeKillSeconds = 1 });
        _runner.Seal.Difference(await Inspect(mismatchedId), mismatched, false, true).ShouldBe("tmpfs", "control: its seal is old");
        // A shared room's machine is kept too (Task 6): it is stopped and stays, like a person's.
        var room = PodmanFixture.NewKey();
        (await Run(room, "true")).ExitCode.ShouldBe(0);
        var roomId = (await ContainersOf(room)).ShouldHaveSingleItem().ID;
        (await Inspect(runningId)).State.Running.ShouldBeTrue("control: the running match runs");

        var restarted = await RunnerAsync(folder: Path.GetDirectoryName(_runner.Egress.HostFolder(running)));
        await restarted.Containers.ReapOrphansAsync(CancellationToken.None);

        var left = await OwnedAsync();
        left.Select(c => c.ID).OrderBy(i => i).ShouldBe(new[] { sleepingId, runningId, roomId }.OrderBy(i => i),
            "left: " + string.Join(", ", left.Select(c => c.Names.FirstOrDefault() + " " + c.State)));
        foreach (var c in left) c.State.ShouldBe("exited", c.Names.FirstOrDefault());
        foreach (var gone in new[] { createdId, unlabelledId, mismatchedId }) (await Exists(gone)).ShouldBeFalse(gone);

        // All three wake under the new start, with its socket.
        foreach (var (key, id) in new[] { (running, runningId), (sleeping, sleepingId), (room, roomId) })
        {
            (await Tunnel(key, restarted)).ShouldBe(Established, key);
            (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(id);
        }
    }

    // ---- 5. two commands into one sleeping machine ----------------------------------------------------------

    [Fact]
    public async Task two_commands_into_a_sleeping_machine_both_run()
    {
        var spy = new SpyDocker(podman.Docker);
        var runner = await RunnerAsync(docker: spy);
        var key = PodmanFixture.NewPrivateKey();
        (await PodmanFixture.Bash(runner, key, "true")).ExitCode.ShouldBe(0);
        var id = (await ContainersOf(key)).ShouldHaveSingleItem().ID;
        _clock.Advance(PastIdle);
        (await runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        var stopped = await Inspect(id);
        stopped.State.Running.ShouldBeFalse();
        spy.Starts.Clear();
        // A slow start: a second command that got the key's lock while it is under way would see the machine still stopped.
        spy.StartDelay = TimeSpan.FromSeconds(2);

        var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PodmanFixture.Bash(runner, key, "echo ok")));
        spy.StartDelay = TimeSpan.Zero;
        foreach (var r in runs) r.Stdout.ShouldBe("ok\n", r.Stderr);
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(id);
        spy.Starts.Count(s => s == id).ShouldBe(1, "the machine was started more than once");
        var woken = await Inspect(id);
        woken.State.StartedAt.ShouldNotBe(stopped.State.StartedAt);
        // A later command finds it running: no other start.
        (await PodmanFixture.Bash(runner, key, "echo ok")).Stdout.ShouldBe("ok\n");
        (await Inspect(id)).State.StartedAt.ShouldBe(woken.State.StartedAt);
        spy.Starts.Count(s => s == id).ShouldBe(1);
    }

    // ---- 6. a restore keeps it, a delete removes it ---------------------------------------------------------

    [Theory]
    [InlineData("asleep")]
    [InlineData("running a job")]
    public async Task a_restore_keeps_the_machine_and_a_delete_removes_it(string state)
    {
        var key = PodmanFixture.NewPrivateKey();
        await InstallKeptAsync(key);
        (await Run(key, "echo one > /workspace/a")).ExitCode.ShouldBe(0);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        var change = await _runner.RunAsync(new RunSpec(key, ["bash", "--noprofile", "--norc", "-c", "echo two > /workspace/a"], null, TimeSpan.FromSeconds(30),
            SandboxLimits.MaxOutputBytes, x), CancellationToken.None);
        change.Checkpoint.ShouldBe(CheckpointState.Created);
        var id = (await ContainersOf(key)).ShouldHaveSingleItem().ID;
        if (state == "asleep")
        {
            _clock.Advance(PastIdle);
            (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        }
        else
        {
            (await Run(key, "nohup sleep 3061 >/dev/null 2>&1 &")).ExitCode.ShouldBe(0);
            (await Run(key, "pgrep -f '^sleep 3061$' >/dev/null && echo running")).Stdout.ShouldBe("running\n", "control: the job runs");
        }

        (await _runner.RestoreAsync(key, x, CancellationToken.None)).ShouldBeTrue();
        var restored = await Inspect(id);
        restored.State.Running.ShouldBeFalse("the restore left the machine running");
        Reserved().ShouldBe(0, "the stopped machine still holds its memory");

        var after = await Run(key, "cat /workspace/a; dpkg -s kept >/dev/null && echo installed; pgrep -f '^sleep 3061$' >/dev/null || echo ended");
        after.ExitCode.ShouldBe(0, after.Stderr);
        after.Stdout.ShouldBe("one\ninstalled\nended\n");
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(id, "the restore replaced the machine");
        (await Inspect(id)).State.Running.ShouldBeTrue("the next command did not start the machine again");
        Reserved().ShouldBe(_runner.Seal.MemoryBytes);

        // A delete removes the container and its writable layer.
        var layer = (await Inspect(id)).GraphDriver?.Data?.TryGetValue("UpperDir", out var upper) == true ? upper : null;
        layer.ShouldNotBeNull("the engine reports no UpperDir for the machine's layer");
        Directory.Exists(layer).ShouldBeTrue("control: the layer is there before the delete");
        await _runner.DeleteWorkspaceAsync(key, CancellationToken.None);
        (await Exists(id)).ShouldBeFalse();
        Directory.Exists(layer).ShouldBeFalse("the machine's layer outlived the delete");
        Reserved().ShouldBe(0, "a deleted machine still holds its memory");
    }

    /// <summary>A key that is not kept (a scratch one) is still removed by a restore's preempt; a room's machine is kept now (the row below).</summary>
    [Theory]
    [InlineData("scratch")]
    public async Task a_restore_of_a_key_that_is_not_kept_removes_its_container(string kind)
    {
        var key = PodmanFixture.NewKey(kind);
        var id = await _runner.Containers.EnsureAsync(key, CancellationToken.None);
        IList<ContainerListResponse> during = null;
        await _runner.Containers.PreemptAsync(key, async () =>
        {
            during = await ContainersOf(key);
            return 0;
        }, CancellationToken.None, keepMachine: true);
        during.ShouldBeEmpty();
        (await Exists(id)).ShouldBeFalse();
    }

    /// <summary>
    /// A restore's preempt stops a room's machine and keeps it (Task 6), as it does a person's: while the restore works the machine is there
    /// and not running, and the next command starts the same one again, with what was left in it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_restore_stops_and_keeps_a_room_machine(bool containers)
    {
        var key = PodmanFixture.NewKey();
        _runner.SetMachineFlag(key, containers);
        (await Run(key, "echo kept > /var/tmp/kept")).ExitCode.ShouldBe(0);
        var id = (await ContainersOf(key)).ShouldHaveSingleItem().ID;
        bool? runningDuring = null;
        await _runner.Containers.PreemptAsync(key, async () =>
        {
            runningDuring = (await Inspect(id)).State.Running;
            return 0;
        }, CancellationToken.None, keepMachine: true);
        runningDuring.ShouldBe(false, "the restore worked beside a running machine");
        (await Run(key, "cat /var/tmp/kept")).Stdout.ShouldBe("kept\n");
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(id, "the restore removed the room's machine");
    }

    // ---- 7. a machine that cannot start ---------------------------------------------------------------------

    [Fact]
    public async Task a_machine_that_cannot_start_is_replaced()
    {
        var key = PodmanFixture.NewPrivateKey();
        // The forwarder is a link to python3: without it, the machine's command cannot run, so it cannot boot.
        (await Run(key, "sudo -n rm -f /usr/bin/python3* && echo gone")).Stdout.ShouldBe("gone\n");
        var broken = (await ContainersOf(key)).ShouldHaveSingleItem().ID;
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        (await Inspect(broken)).State.Running.ShouldBeFalse();

        var run = await Run(key, "echo ok");
        run.Stdout.ShouldBe("ok\n", run.Stderr);
        var healed = (await ContainersOf(key)).ShouldHaveSingleItem();
        healed.ID.ShouldNotBe(broken);
        (await Tunnel(key)).ShouldBe(Established);
        Reserved().ShouldBe(_runner.Seal.MemoryBytes, "the replaced machine is counted once");
    }

    // ---- 8. a server left running ---------------------------------------------------------------------------

    [Fact]
    public async Task a_server_left_running_keeps_the_machine_awake_up_to_a_day()
    {
        var key = PodmanFixture.NewPrivateKey();
        (await Run(key, "nohup python3 -m http.server 8000 >/dev/null 2>&1 & sleep 1; echo started")).Stdout.ShouldBe("started\n");
        var id = (await ContainersOf(key)).ShouldHaveSingleItem().ID;

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(0);
        (await Inspect(id)).State.Running.ShouldBeTrue("a machine with a server running went to sleep");
        _clock.Advance(TimeSpan.FromHours(podman.Settings(_prefix).AwakeHours));
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);
        (await Inspect(id)).State.Running.ShouldBeFalse("past AwakeHours, the machine is still up");

        // 600 threads asleep in one process, left running: under the pids limit less 64, not a fork bomb's leftovers.
        var limit = podman.Settings(_prefix).PidsLimit;
        (await Run(key, "nohup python3 -c 'import threading, time\nfor _ in range(600): threading.Thread(target=time.sleep, args=(3600,)).start()\ntime.sleep(3600)' >/dev/null 2>&1 & echo started"))
            .Stdout.ShouldBe("started\n");
        await WaitForPidsAsync(id, 600);
        var started = (await Inspect(id)).State.StartedAt;
        var next = await Run(key, "pgrep -f 'range\\(600\\)' >/dev/null && echo threads");
        next.Stdout.ShouldBe("threads\n", $"the machine was restarted at the next command (pids limit {limit}): " + next.Stderr);
        (await Inspect(id)).State.StartedAt.ShouldBe(started);
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(id);

        // Control: a fork bomb's leftovers, more than the limit less 64 with nothing in flight, restart the machine (the same
        // one, with its layer) at the next command.
        (await Run(key, "pkill -f 'range\\(600\\)'; true")).ExitCode.ShouldBe(0);
        var left = limit - 40;
        (await Run(key, $"for i in $(seq {left}); do nohup sleep 3071 >/dev/null 2>&1 & done; echo left", seconds: 120)).Stdout.ShouldBe("left\n");
        await WaitForPidsAsync(id, limit - 64);
        var bombed = (await Inspect(id)).State.StartedAt;
        var after = await Run(key, "pgrep -c -f '^sleep 3071$' || true");
        after.Stdout.ShouldBe("0\n", "the leftovers outlived the next command: " + after.Stderr);
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(id, "the machine was replaced, not restarted");
        (await Inspect(id)).State.StartedAt.ShouldNotBe(bombed);
    }

    // ---- 9. the memory sum ----------------------------------------------------------------------------------

    [Fact]
    public async Task the_memory_sum_refuses_with_the_sentence()
    {
        await using var host = await podman.StartHostAsync(_prefix, b =>
        {
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string> { ["Sandbox:TotalMemoryMb"] = "5000", ["Sandbox:MemoryMb"] = "2048" });
            b.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
        });
        var runner = host.Services.GetRequiredService<PodmanSandboxRunner>();
        var client = PodmanFixture.Client(host);
        const string Refused =
            "This machine can't start now: running machines already use 4096 MB of the 5000 MB the sandbox has, and it needs 2048 MB. It can start once another machine goes to sleep.";

        var first = PodmanFixture.NewPrivateKey();
        (await RunOver(client, first)).StatusCode.ShouldBe(HttpStatusCode.OK);
        // Two keys racing for the last room: exactly one gets it.
        var (a, b) = (PodmanFixture.NewPrivateKey(), PodmanFixture.NewPrivateKey());
        var raced = await Task.WhenAll(RunOver(client, a), RunOver(client, b));
        raced.Count(r => r.StatusCode == HttpStatusCode.OK).ShouldBe(1);
        var lost = raced.Single(r => r.StatusCode != HttpStatusCode.OK);
        lost.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await lost.Content.ReadFromJsonAsync<ProblemDetails>()).Title.ShouldBe(Refused);

        var third = PodmanFixture.NewPrivateKey();
        var refused = await RunOver(client, third);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync<ProblemDetails>()).Title.ShouldBe(Refused);
        (await ContainersOf(third)).ShouldBeEmpty("a refused machine was made");
        runner.Containers.Admission.ReservedBytes.ShouldBe(2 * 2048 * MiB);

        // "It can start once another machine goes to sleep."
        _clock.Advance(PastIdle);
        await runner.Containers.ReapIdleAsync(CancellationToken.None);
        runner.Containers.Admission.ReservedBytes.ShouldBe(0, "the sleeping machines still hold their memory");
        (await RunOver(client, third)).StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.Containers.Admission.ReservedBytes.ShouldBe(2048 * MiB);
    }

    /// <summary>
    /// A reservation whose container went without the service seeing it go (removed behind its back, or a removal that timed out
    /// and that the engine finished later) is released by the next idle pass, so the memory it held can be used again.
    /// </summary>
    [Fact]
    public async Task a_reservation_whose_container_went_unseen_is_released_by_the_next_pass()
    {
        var runner = await RunnerAsync(s => s.TotalMemoryMb = 2 * 2048);
        var (a, b, c) = (PodmanFixture.NewPrivateKey(), PodmanFixture.NewPrivateKey(), PodmanFixture.NewPrivateKey());
        (await PodmanFixture.Bash(runner, a, "true")).ExitCode.ShouldBe(0);
        (await PodmanFixture.Bash(runner, b, "true")).ExitCode.ShouldBe(0);
        await Should.ThrowAsync<MachineRefusedException>(() => PodmanFixture.Bash(runner, c, "true"));

        await podman.Docker.Containers.RemoveContainerAsync((await ContainersOf(a)).ShouldHaveSingleItem().ID, new ContainerRemoveParameters { Force = true });
        await Should.ThrowAsync<MachineRefusedException>(() => PodmanFixture.Bash(runner, c, "true"));   // control: still held
        await runner.Containers.ReapIdleAsync(CancellationToken.None);
        runner.Containers.Admission.ReservedBytes.ShouldBe(2048 * MiB, "only the machine that runs is counted");
        (await PodmanFixture.Bash(runner, c, "echo ok")).Stdout.ShouldBe("ok\n");
    }

    /// <summary>A socket that cannot be made when a machine wakes is the command's error: the machine and what is installed in it stay.</summary>
    [Fact]
    public async Task a_socket_that_cannot_be_made_keeps_the_machine()
    {
        var key = PodmanFixture.NewPrivateKey();
        await InstallKeptAsync(key);
        var id = (await ContainersOf(key)).ShouldHaveSingleItem().ID;
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1);

        var folder = Path.GetDirectoryName(_runner.Egress.HostFolder(key));
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Exception failed = null;
        try
        {
            await Run(key, "echo never");
        }
        catch (Exception e)
        {
            failed = e;
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
        failed.ShouldNotBeNull("the command ran without its socket");
        failed.ShouldBeAssignableTo<UnauthorizedAccessException>(failed.ToString());
        (await Exists(id)).ShouldBeTrue("a socket error replaced the machine");
        Reserved().ShouldBe(0);

        var run = await Run(key, "dpkg -s kept >/dev/null && kept");
        run.Stdout.ShouldBe("kept-ran\n", run.Stderr);
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(id);
    }

    /// <summary>A sleep sizes its own machine only, and a size the engine cannot give keeps the last one (the disk warning stays).</summary>
    [Fact]
    public async Task a_sleeping_machine_is_measured_alone_and_keeps_its_last_size()
    {
        var spy = new SpyDocker(podman.Docker);
        var runner = await RunnerAsync(s => s.DiskWarnMb = 5, docker: spy);
        var key = PodmanFixture.NewPrivateKey();
        (await PodmanFixture.Bash(runner, key, "sudo -n dd if=/dev/urandom of=/opt/ten bs=1M count=10 status=none && echo done")).Stdout.ShouldBe("done\n");
        var other = PodmanFixture.NewPrivateKey();
        (await PodmanFixture.Bash(runner, other, "true")).ExitCode.ShouldBe(0);   // another machine, also put to sleep
        _clock.Advance(PastIdle);
        spy.SizeLists.Clear();
        (await runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(2);
        // Each sleep asks for its own machine's size only.
        var sized = spy.SizeLists.ToArray();
        sized.Length.ShouldBe(2);
        foreach (var list in sized)
        {
            list.Filters.ShouldContainKey("name");
            list.Filters["name"].Keys.Count.ShouldBe(1);
        }
        sized.Select(l => l.Filters["name"].Keys.Single()).ShouldBe([SandboxNames.Container(_prefix, key), SandboxNames.Container(_prefix, other)], ignoreOrder: true);
        DiskWarnings(await runner.StatusAsync(CancellationToken.None)).ShouldHaveSingleItem().ShouldStartWith("1 machines");

        // Woken and asleep again, with the engine failing to size it: the last size stands.
        (await PodmanFixture.Bash(runner, key, "true")).ExitCode.ShouldBe(0);
        spy.FailSizes = true;
        _clock.Advance(PastIdle);
        await runner.Containers.ReapIdleAsync(CancellationToken.None);
        (await Inspect((await ContainersOf(key)).ShouldHaveSingleItem().ID)).State.Running.ShouldBeFalse();
        DiskWarnings(await runner.StatusAsync(CancellationToken.None)).ShouldHaveSingleItem("a failed measurement erased the last one").ShouldStartWith("1 machines");
    }

    /// <summary>The check and the reservation are one step: many keys racing for a few slots never get more than those.</summary>
    [Fact]
    public async Task the_memory_sum_admits_no_more_than_its_slots_under_a_race()
    {
        const int Slots = 3, Racers = 16;
        for (var round = 0; round < 2000; round++)
        {
            var admission = new MachineAdmission(new SandboxSettings { MemoryMb = 2048, TotalMemoryMb = Slots * 2048 });
            using var start = new Barrier(Racers);
            var admitted = 0;
            await Task.WhenAll(Enumerable.Range(0, Racers).Select(i => Task.Run(() =>
            {
                start.SignalAndWait();
                try
                {
                    admission.Reserve($"k{i}", 2048 * MiB);
                    Interlocked.Increment(ref admitted);
                }
                catch (MachineRefusedException) { }
            }))).WaitAsync(TimeSpan.FromSeconds(30));
            admitted.ShouldBe(Slots, $"round {round}");
        }
    }

    // ---- 11. the disk warning -------------------------------------------------------------------------------

    [Fact]
    public async Task the_disk_warning_names_the_count()
    {
        var runner = await RunnerAsync(s => s.DiskWarnMb = 5);
        var big = PodmanFixture.NewPrivateKey();
        var small = PodmanFixture.NewPrivateKey();
        (await PodmanFixture.Bash(runner, big, "sudo -n dd if=/dev/urandom of=/opt/ten bs=1M count=10 status=none && echo done")).Stdout.ShouldBe("done\n");
        (await PodmanFixture.Bash(runner, small, "true")).ExitCode.ShouldBe(0);
        // Control: nothing is measured while they run.
        (await runner.StatusAsync(CancellationToken.None)).Warnings.ShouldNotContain(w => w.Contains("of disk each", StringComparison.Ordinal));

        _clock.Advance(PastIdle);
        (await runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(2);
        var status = await runner.StatusAsync(CancellationToken.None);
        var warning = status.Warnings.Where(w => w.Contains("of disk each", StringComparison.Ordinal)).ShouldHaveSingleItem(string.Join(" | ", status.Warnings));
        warning.ShouldMatch(@"^1 machines use more than [0-9.]+ GB of disk each \([0-9.]+ GB in all\)\. Deleting a chat deletes its machine; an undo keeps it\.$");
        status.Machine.ShouldBe(new MachineInfo(2048, 0, 5 * MiB, ImageHasContainers: true));
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private const string Established = "HTTP/1.1 200 Connection established\r\n";

    /// <summary>A runner on this test's prefix and clock whose core is the stand-in; in <paramref name="folder"/>, a restart of a service that used it.</summary>
    private Task<PodmanSandboxRunner> RunnerAsync(Action<SandboxSettings> configure = null, IDockerClient docker = null, string folder = null) =>
        podman.StartRunnerAsync(_prefix, docker: docker, time: _clock, configure: s =>
        {
            s.EgressCore = _core.Address;
            if (folder is not null) s.EgressDirectory = folder;
            configure?.Invoke(s);
        });

    private Task<RunResult> Run(string key, string command, int seconds = 60) => PodmanFixture.Bash(_runner, key, command, seconds);

    private long Reserved() => _runner.Containers.Admission.ReservedBytes;

    private static List<string> DiskWarnings(SandboxStatus status) => [.. status.Warnings.Where(w => w.Contains("of disk each", StringComparison.Ordinal))];

    /// <summary>Builds a one-file package <c>kept</c> (its <c>/usr/bin/kept</c> prints <c>kept-ran</c>) and installs it with <c>sudo dpkg -i</c>.</summary>
    private async Task InstallKeptAsync(string key)
    {
        var install = await Run(key, """
            set -e
            mkdir -p /workspace/deb/kept/DEBIAN /workspace/deb/kept/usr/bin
            printf 'Package: kept\nVersion: 1.0\nArchitecture: all\nMaintainer: test <test@example.test>\nDescription: kept\n' > /workspace/deb/kept/DEBIAN/control
            printf '#!/bin/sh\necho kept-ran\n' > /workspace/deb/kept/usr/bin/kept
            chmod 0755 /workspace/deb/kept/usr/bin/kept
            dpkg-deb --root-owner-group --build /workspace/deb/kept /workspace/deb/kept.deb >/dev/null
            sudo -n dpkg -i /workspace/deb/kept.deb >/dev/null
            rm -rf /workspace/deb
            kept
            """);
        install.ExitCode.ShouldBe(0, install.Stderr);
        install.Stdout.ShouldBe("kept-ran\n");
    }

    /// <summary>A CONNECT through the workspace's forwarder: the first line of the answer.</summary>
    private async Task<string> Tunnel(string key, PodmanSandboxRunner runner = null)
    {
        var run = await PodmanFixture.Bash(runner ?? _runner, key,
            "exec 3<>/dev/tcp/127.0.0.1/3128 && printf 'CONNECT probe.test:443 HTTP/1.1\\r\\n\\r\\n' >&3 && head -n 1 <&3");
        return run.Stdout + run.Stderr;
    }

    private static Task<HttpResponseMessage> RunOver(HttpClient client, string key) =>
        client.PostAsJsonAsync($"/v1/workspaces/{key}/runs", new RunRequest("echo ok", null, 60));

    private List<string> Preambles() =>
        [.. _core.Preambles.Select(p => string.Join(' ', p.TrimEnd('\n').Split(' ').Skip(2)))];

    private static string[] Mounts(ContainerInspectResponse inspect) =>
        [.. inspect.Mounts.Select(m => $"{m.Type} {(m.Type == "volume" ? m.Name : m.Source)} {m.Destination} {m.RW}").Order(StringComparer.Ordinal)];

    private async Task<string> ImagePathAsync() =>
        (await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image)).Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal));

    /// <summary>Builds <c>FROM <paramref name="from"/></c> with one label more, under <paramref name="tag"/>.</summary>
    private async Task BuildChildAsync(string tag, string from)
    {
        using var context = new MemoryStream();
        await using (var tar = new TarWriter(context, TarEntryFormat.Pax, leaveOpen: true))
        {
            var dockerfile = Encoding.UTF8.GetBytes($"FROM {from}\nLABEL mstest.child=\"1\"\n");
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "Dockerfile") { DataStream = new MemoryStream(dockerfile) });
        }
        context.Position = 0;
        await podman.Docker.Images.BuildImageFromDockerfileAsync(new ImageBuildParameters { Dockerfile = "Dockerfile", Tags = [tag], Remove = true },
            context, null, null, new Progress<JSONMessage>());
    }

    private async Task<IList<ContainerListResponse>> ContainersOf(string key, string prefix = null)
    {
        var name = SandboxNames.Container(prefix ?? _prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).ToList();
    }

    private async Task<IList<ContainerListResponse>> OwnedAsync()
    {
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/').StartsWith(_prefix + "-", StringComparison.Ordinal))).ToList();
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

    /// <summary>The real engine, with every container start recorded (the id or name it was asked to start).</summary>
    private sealed class SpyDocker : IDockerClient
    {
        private readonly IDockerClient _inner;
        private readonly IContainerOperations _containers;

        public SpyDocker(IDockerClient inner)
        {
            _inner = inner;
            _containers = StalledEngineTests.Stalling<IContainerOperations>.Wrap(inner.Containers, () => [], Record);
        }

        public System.Collections.Concurrent.ConcurrentQueue<string> Starts { get; } = new();
        /// <summary>Every list that asks for sizes.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<ContainersListParameters> SizeLists { get; } = new();
        /// <summary>A list that asks for sizes fails, as an engine that cannot walk the layers in time.</summary>
        public volatile bool FailSizes;
        /// <summary>How long each start waits before the engine is asked.</summary>
        public TimeSpan StartDelay { get; set; }

        private object Record(MethodInfo method, object[] args)
        {
            if (method.Name == nameof(IContainerOperations.StartContainerAsync) && args?[0] is string id)
            {
                Starts.Enqueue(id);
                if (StartDelay > TimeSpan.Zero) return DelayedAsync(StartDelay, () => (Task<bool>)method.Invoke(_inner.Containers, args));
            }
            if (method.Name == nameof(IContainerOperations.ListContainersAsync) && args?[0] is ContainersListParameters { Size: true } list)
            {
                SizeLists.Enqueue(list);
                if (FailSizes) return Task.FromException<IList<ContainerListResponse>>(new DockerApiException(HttpStatusCode.InternalServerError, "fault"));
            }
            return null;
        }

        private static async Task<bool> DelayedAsync(TimeSpan delay, Func<Task<bool>> then)
        {
            await Task.Delay(delay);
            return await then();
        }

        public ResolvedClientOptions Options => _inner.Options;
        public IContainerOperations Containers => _containers;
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
