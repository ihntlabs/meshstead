using System.Diagnostics;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The microVM backend under the host's own exec flow and machine decisions (<see cref="SandboxRunner"/>, <see cref="WorkspaceMachines"/>),
/// on stand-in VMMs whose guests speak the real protocol on the machine's real <c>sock/v</c> (<see cref="FakeLauncher"/>): no KVM, so
/// these run everywhere. The exec rows are Meshstead.Sandbox.Tests' ExecDecisionTests on this backend (their phase tokens, and who ends
/// a command's group in each kind of machine); the machine rows are its contract (Create and Start throw only once the machine is not
/// running, a machine that booted before is stopped, never only made, its own looks only are compared) and its boot rules. Each row
/// ends with the recording backend's contract check (<see cref="VmRig.Audit"/>). No wall clock fires a bound: the
/// <see cref="SteppedClock"/> does, when a row moves it.
/// </summary>
public sealed class VmDecisionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    /// <summary>Real time, far past anything a row waits for: a hang fails the row instead of stalling the suite.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    /// <summary>Real time a row gives something that must not happen, to show it did not; and the host to take in a piece of output.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    /// <summary>Who ends a command's group: root (from the lower) where commands have root (a person's machine, and a room's as installed); the agent elsewhere.</summary>
    private static readonly (MachineKind Kind, string User)[] Killers = [(MachineKind.Person, "root"), (MachineKind.Room, "root"), (MachineKind.Scratch, "agent")];

    /// <summary>
    /// One command's extra environment (the fixed Git-transport entries a Git descriptor makes, <see cref="RunSpec.ExtraEnvironment"/>):
    /// appended after the profile's variables on the agent's command execs, never on a service exec or a root one, so a per-command
    /// environment changes nothing the machine itself was made with.
    /// </summary>
    private static readonly string[] GitEnv = ["GIT_CONFIG_COUNT=1", "GIT_TERMINAL_PROMPT=0"];

    [Theory]
    [InlineData("phase one runs under the budget")]
    [InlineData("phase two runs under the deadline")]
    [InlineData("a refused exec in a kept machine heals it once; otherwise the refusal is the error it was")]
    [InlineData("an abandoned command's group is killed at once, by the key's killer")]
    [InlineData("past its timeout the group is killed after the grace; a killer that fails ends the machine")]
    [InlineData("an exit 137 with more memory kills is out of memory, read from the guest's work cgroup")]
    [InlineData("a service exec gets no stdin, a command gets its stdin")]
    [InlineData("the agent gets the profile's variables in the workspace; root runs from the lower, in /, with none")]
    [InlineData("a command's extra environment rides after the profile's variables; a service exec and root get none")]
    public async Task the_host_runs_it_in_a_microvm(string row)
    {
        switch (row)
        {
            case "phase one runs under the budget": await PhaseOneUnderTheBudget(); break;
            case "phase two runs under the deadline": await PhaseTwoUnderTheDeadline(); break;
            case "a refused exec in a kept machine heals it once; otherwise the refusal is the error it was": await RefusedHeals(); break;
            case "an abandoned command's group is killed at once, by the key's killer":
                foreach (var (kind, user) in Killers) await AbandonedKilled(kind, user);
                break;
            case "past its timeout the group is killed after the grace; a killer that fails ends the machine":
                foreach (var (kind, user) in Killers) await TimedOutKilled(kind, user);
                break;
            case "an exit 137 with more memory kills is out of memory, read from the guest's work cgroup": await OutOfMemory(); break;
            case "a service exec gets no stdin, a command gets its stdin": await ServiceGetsNoStdin(); break;
            case "the agent gets the profile's variables in the workspace; root runs from the lower, in /, with none": await Environments(); break;
            case "a command's extra environment rides after the profile's variables; a service exec and root get none": await ExtraEnvironment(); break;
            default: throw new ArgumentOutOfRangeException(nameof(row), row, "no such row");
        }
    }

    private static async Task PhaseOneUnderTheBudget()
    {
        var fake = new FakeLauncher { Configure = v => v.StallConnect = n => n > 0 };
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var run = rig.Runner.RunAsync(Spec(VmRig.NewKey(MachineKind.Person)), Ct);
        await Spawned(fake, 0).ExecConnected.Task.WaitAsync(Bound, Ct);

        clock.Advance(Timeout);

        (await Task.WhenAny(run, Task.Delay(Bound, Ct))).ShouldBe(run, "phase one outlived the request's budget");
        (await run).End.ShouldBe(RunEnd.NotStarted, "a command that was never started was said to have run");
        fake.Spawned[0].Execs.ShouldBeEmpty("an exec was sent past a CONNECT that was never answered");
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task PhaseTwoUnderTheDeadline()
    {
        var command = Signal();
        var fake = new FakeLauncher
        {
            Configure = v =>
            {
                // A transport that stalls: the guest takes the command and says nothing, and nothing but the host's own bounds ends it.
                v.KeepConnectionsOnExit = true;
                v.Answer = e => e.IsCommand ? Task.FromResult(command.TrySetResult()) : FakeVmm.DefaultAnswer(e);
            },
        };
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var run = rig.Runner.RunAsync(Spec(VmRig.NewKey(MachineKind.Person)), Ct);
        await command.Task.WaitAsync(Bound, Ct);

        clock.Advance(Timeout);
        (await Task.WhenAny(run, Task.Delay(Quiet, Ct))).ShouldNotBe(run, "phase two ended at the budget: it has until the backstop");

        clock.Advance(SandboxRunner.Backstop);
        var result = await run.WaitAsync(Bound, Ct);
        result.End.ShouldBeOneOf([RunEnd.TimedOut, RunEnd.Lost], "a command whose guest stalled did not end by the backstop");
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task RefusedHeals()
    {
        var fake = new FakeLauncher();
        // A mark on the first machine's layer: it is still there when the command runs, so the heal did not replace a layer that booted.
        var mark = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        // The first machine's VMM ends as the command's exec arrives: the backend refuses it, as not running.
        fake.Configure = v =>
        {
            if (fake.Spawned.Count == 0)
            {
                v.DieOnConnect = n => n == 1;
                File.SetLastWriteTimeUtc(v.Spec.Folders.LayerImage, mark);
            }
            v.Answer = async e =>
            {
                if (!e.IsCommand) { await FakeVmm.DefaultAnswer(e); return; }
                await e.StdoutAsync("4242 0\nhealed\n");
                await e.ExitAsync(0);
            };
        };
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());
        var key = VmRig.NewKey(MachineKind.Person);

        var result = await rig.Runner.RunAsync(Spec(key), Ct).WaitAsync(Bound, Ct);

        result.End.ShouldBe(RunEnd.Exited);
        result.Stdout.ShouldBe("healed\n");
        fake.Spawned.Count.ShouldBe(2, "the kept machine was not started again once, with the command run in the new VMM");
        File.GetLastWriteTimeUtc(rig.Folders(key).LayerImage).ShouldBe(mark, "a machine that booted lost its layer to a heal (only a VMM that exits before its guest answers does)");
        rig.Audit().ShouldBeEmpty();

        // A key that is not kept is not healed: the refusal is the error it was (its cause), never the seam's wrapper.
        fake.Configure = v => v.DieOnConnect = n => n == 1;
        var spawned = fake.Spawned.Count;
        var refused = await Should.ThrowAsync<Exception>(() => rig.Runner.RunAsync(Spec(VmRig.NewKey(MachineKind.Scratch)), Ct).WaitAsync(Bound, Ct));
        refused.ShouldNotBeOfType<MachineExecRefusedException>("the host was handed the seam's wrapper, not its cause");
        fake.Spawned.Count.ShouldBe(spawned + 1, "a scratch machine was healed");
    }

    private static async Task AbandonedKilled(MachineKind kind, string user)
    {
        FakeExec? command = null;
        var started = Signal();
        var fake = new FakeLauncher
        {
            Configure = v => v.Answer = async e =>
            {
                if (e.IsCommand)
                {
                    command = e;
                    await e.StdoutAsync("4242 0\n");
                    started.TrySetResult();
                    return;
                }
                if (e.Request.Argv.Contains("-KILL"))
                {
                    // The group is gone: the command's output ends with it.
                    await command!.ExitAsync(137);
                    await e.ExitAsync(0);
                    return;
                }
                await FakeVmm.DefaultAnswer(e);
            },
        };
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = rig.Runner.RunAsync(Spec(VmRig.NewKey(kind)), abandon.Token);
        await started.Task.WaitAsync(Bound, Ct);
        await Task.Delay(Quiet, Ct);   // the host takes in the wrapper's line (the group to kill)

        await abandon.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(Bound, Ct));
        var execs = fake.Spawned[0].Execs.ToList();
        var killer = execs.SingleOrDefault(e => e.Request.Argv.Contains("-KILL"));
        killer.ShouldNotBeNull($"the abandoned command's group in a {kind} machine was not killed");
        killer.Request.User.ShouldBe(user, $"the group in a {kind} machine was not killed by the key's killer");
        killer.Request.Argv.ShouldBe(user == "root" ? LowerHeads.Run("/usr/bin/kill", ["-KILL", "--", "-4242"]) : ["/usr/bin/kill", "-KILL", "--", "-4242"]);
        if (user == "root")
        {
            killer.Request.Cwd.ShouldBe("/");
            killer.Request.Env.ShouldBeEmpty("a root exec was given an environment");
        }
        else execs.ShouldNotContain(e => e.Request.User == "root", $"a command's group in a {kind} machine was killed as root");
        execs.ShouldNotContain(e => e.IsGuestSleep, "the group kill ended the command: its machine was stopped all the same");
        fake.Spawned[0].Killed.ShouldBeFalse("the group kill ended the command: its machine was removed all the same");
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task TimedOutKilled(MachineKind kind, string user)
    {
        FakeExec? command = null;
        var started = Signal();
        var fake = new FakeLauncher
        {
            Configure = v => v.Answer = async e =>
            {
                if (e.IsCommand)
                {
                    command = e;
                    await e.StdoutAsync("4242 0\n");
                    started.TrySetResult();
                    return;
                }
                // A killer that could not kill what was left (no room to fork, say).
                if (e.Request.Argv.Contains(SandboxRunner.GroupKiller)) { await e.ExitAsync(1); return; }
                await FakeVmm.DefaultAnswer(e);
            },
        };
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var run = rig.Runner.RunAsync(Spec(VmRig.NewKey(kind)), Ct);
        await started.Task.WaitAsync(Bound, Ct);
        await Task.Delay(Quiet, Ct);

        clock.Advance(Timeout);
        await command!.ExitAsync(124);   // timeout's TERM ended the command; a child that ignored it may be left

        var result = await run.WaitAsync(Bound, Ct);
        result.End.ShouldBe(RunEnd.TimedOut);
        result.ExitCode.ShouldBe(124);
        var execs = fake.Spawned[0].Execs.ToList();
        var killer = execs.FindIndex(e => e.Request.Argv.Contains(SandboxRunner.GroupKiller));
        killer.ShouldBeGreaterThan(0, $"the group in a {kind} machine was not killed after the grace");
        execs[killer].Request.User.ShouldBe(user, $"the group in a {kind} machine was not killed by the key's killer");
        execs[killer].Request.Argv.ShouldBe(user == "root"
            ? LowerHeads.Run("/bin/bash", ["-c", SandboxRunner.GroupKiller, "4242"])
            : ["/bin/bash", "-c", SandboxRunner.GroupKiller, "4242"]);
        if (user != "root") execs.ShouldNotContain(e => e.Request.User == "root" && !e.IsGuestSleep, $"a command's group in a {kind} machine was killed as root");
        if (kind == MachineKind.Scratch)
        {
            // Not kept: removed (its VMM killed).
            fake.Spawned[0].Killed.ShouldBeTrue("a killer that failed did not end the scratch machine the command was alone in");
        }
        else
        {
            // Kept: stopped, keeping its layer: guest-sleep, as root from the lower, after the killer.
            var sleep = execs.FindIndex(e => e.IsGuestSleep);
            sleep.ShouldBeGreaterThan(killer, $"a killer that failed did not stop the {kind} machine the command was alone in");
            execs[sleep].Request.User.ShouldBe("root");
            execs[sleep].Request.Argv.ShouldBe(LowerHeads.Script(LowerHeads.GuestSleep));
            execs[sleep].Request.Cwd.ShouldBe("/");
        }
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task OutOfMemory()
    {
        var fake = new FakeLauncher
        {
            Configure = v => v.Answer = async e =>
            {
                if (e.IsCommand)
                {
                    await e.StdoutAsync("4242 0\n");
                    await e.ExitAsync(137);
                    return;
                }
                // The guest's commands' cgroup is work (guest-init makes it): its memory events are there, and nowhere else.
                if (e.Request.Argv.SequenceEqual(["/bin/cat", "/sys/fs/cgroup/work/memory.events"]) && e.Request.User == "agent")
                {
                    await e.StdoutAsync("low 0\noom_kill 1\n");
                    await e.ExitAsync(0);
                    return;
                }
                await FakeVmm.DefaultAnswer(e);
            },
        };
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());

        var result = await rig.Runner.RunAsync(Spec(VmRig.NewKey(MachineKind.Person)), Ct).WaitAsync(Bound, Ct);

        result.End.ShouldBe(RunEnd.OutOfMemory);
        var command = fake.Spawned[0].Execs.First(e => e.IsCommand);
        command.Request.Argv[2].ShouldContain($"done <{MicroVmBackend.MemoryEvents};", Case.Sensitive, "the wrapper did not read the guest's work cgroup");
        rig.Backend.MemoryEventsPath.ShouldBe("/sys/fs/cgroup/work/memory.events");
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task ServiceGetsNoStdin()
    {
        var fake = new FakeLauncher
        {
            Configure = v => v.Answer = async e =>
            {
                if (e.IsCommand)
                {
                    await e.StdinEnded.Task.WaitAsync(Bound);
                    await e.StdoutAsync("4242 0\n" + e.Stdin);
                    await e.ExitAsync(137);
                    return;
                }
                if (e.Request.Argv[0] == "/bin/cat")
                {
                    // Its stdin's end comes with the command, before any answer; one that never comes is seen below.
                    try { await e.StdinEnded.Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch (TimeoutException) { }
                    await e.StdoutAsync("oom_kill 0\n");
                    await e.ExitAsync(0);
                    return;
                }
                await FakeVmm.DefaultAnswer(e);
            },
        };
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());

        var result = await rig.Runner.RunAsync(Spec(VmRig.NewKey(MachineKind.Person)) with { Stdin = "line\n" }, Ct).WaitAsync(Bound, Ct);

        result.Stdout.ShouldBe("line\n");
        var execs = fake.Spawned[0].Execs.ToList();
        var command = execs.First(e => e.IsCommand);
        (command.Stdin, command.SawStdinEnd).ShouldBe(("line\n", true), "the command did not get its stdin and its end");
        var read = execs.First(e => e.Request.Argv[0] == "/bin/cat");
        read.StdinFrames.ShouldBe(0);
        read.SawStdinEnd.ShouldBeTrue("a service exec's stdin was left open: it was not given an empty one");
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task Environments()
    {
        var busy = "0";
        var fake = new FakeLauncher
        {
            Configure = v => v.Answer = async e =>
            {
                if (e.IsGuestBusy)
                {
                    await e.StdoutAsync(busy + "\n");
                    await e.ExitAsync(0);
                    return;
                }
                await FakeVmm.DefaultAnswer(e);
            },
        };
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());
        foreach (var kind in new[] { MachineKind.Person, MachineKind.Room, MachineKind.Scratch })
        {
            var key = VmRig.NewKey(kind);
            (await rig.Runner.RunAsync(Spec(key), Ct).WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
            var command = fake.Spawned[^1].Execs.First(e => e.IsCommand);
            command.Request.User.ShouldBe("agent");
            command.Request.Cwd.ShouldBe("/workspace");
            command.Request.Env.ShouldBe(MachineProfile.Variables(kind, VmRig.FakePath, root: kind != MachineKind.Scratch).ToList(), $"a {kind} command's environment is not the profile's with the root image's PATH");
        }

        var person = VmRig.NewKey(MachineKind.Person);
        await rig.Runner.RunAsync(Spec(person), Ct).WaitAsync(Bound, Ct);
        var id = rig.Folders(person).Id16;
        (await rig.Backend.OnlyInfrastructureAsync(id, Ct)).ShouldBeTrue("guest-busy said 0, and the machine was not idle");
        busy = "2";
        (await rig.Backend.OnlyInfrastructureAsync(id, Ct)).ShouldBeFalse("guest-busy said 2, and the machine was idle");
        var count = fake.Spawned[^1].Execs.First(e => e.IsGuestBusy);
        count.Request.User.ShouldBe("root");
        count.Request.Argv.ShouldBe(LowerHeads.Script(LowerHeads.GuestBusy), "guest-busy did not run from the lower with the lower's bash and loader");
        count.Request.Argv[0].ShouldBe(LowerHeads.Loader);
        count.Request.Cwd.ShouldBe("/");
        count.Request.Env.ShouldBeEmpty();
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task ExtraEnvironment()
    {
        var fake = new FakeLauncher
        {
            Configure = v => v.Answer = async e =>
            {
                if (e.IsGuestBusy)
                {
                    await e.StdoutAsync("0\n");
                    await e.ExitAsync(0);
                    return;
                }
                await FakeVmm.DefaultAnswer(e);
            },
        };
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());
        var person = VmRig.NewKey(MachineKind.Person);

        // A command with the fixed Git environment (what a Git-transport descriptor made): the guest sees the profile's
        // variables, then the extra entries, in the descriptor's order.
        (await rig.Runner.RunAsync(Spec(person) with { ExtraEnvironment = GitEnv }, Ct).WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        var command = fake.Spawned[^1].Execs.First(e => e.IsCommand);
        command.Request.Env.ShouldBe([.. MachineProfile.Variables(MachineKind.Person, VmRig.FakePath), .. GitEnv],
            "the command's environment is the profile's with the extra entries appended");

        // A command without one is exactly the profile's: the extra environment is per exec, not a machine change.
        await rig.Runner.RunAsync(Spec(person), Ct).WaitAsync(Bound, Ct);
        fake.Spawned[^1].Execs.Last(e => e.IsCommand).Request.Env
            .ShouldBe(MachineProfile.Variables(MachineKind.Person, VmRig.FakePath).ToList());

        // Asking directly, with a non-null extra environment of the service's own: only the command exec takes it. A
        // service exec as the agent gets exactly the profile's variables, and a root exec gets none at all - the same
        // rule the container backend's Env follows (extras on a command exec only), so a caller that passes extras
        // where the runner never does leaks nothing.
        var id = rig.Folders(person).Id16;
        await using (var service = await rig.Backend.PrepareExecAsync(id, ExecUser.Agent, ["/bin/true"], ExecKind.Service, Ct, GitEnv))
        {
            var session = await service.StartAsync(Ct).WaitAsync(Bound, Ct);
            await session.ExitCodeAsync(Ct).WaitAsync(Bound, Ct);
        }
        var serviceEnv = fake.Spawned[^1].Execs.Last(e => e.Request.Argv is ["/bin/true"]);
        serviceEnv.Request.User.ShouldBe("agent");
        serviceEnv.Request.Env.ShouldBe(MachineProfile.Variables(MachineKind.Person, VmRig.FakePath).ToList(),
            "a service exec took the command's extra environment");

        await using (var root = await rig.Backend.PrepareExecAsync(id, ExecUser.Root, ["/bin/true"], ExecKind.Command, Ct, GitEnv))
        {
            var session = await root.StartAsync(Ct).WaitAsync(Bound, Ct);
            await session.ExitCodeAsync(Ct).WaitAsync(Bound, Ct);
        }
        var rootEnv = fake.Spawned[^1].Execs.Last(e => e.Request.User == "root");
        rootEnv.Request.Env.ShouldBeEmpty("a root exec took an extra environment");

        rig.Audit().ShouldBeEmpty();
    }

    // ------------------------------------------------------------------------------------------------- machines

    [Theory]
    [InlineData("the socket is made before the machine, on create and on wake")]
    [InlineData("a machine that booted before is stopped with its key, and a new host keeps it and wakes the same layer")]
    [InlineData("only this backend's own looks are compared")]
    [InlineData("a foreign key file is refused")]
    [InlineData("a VMM that exits before its guest answers is replaced once")]
    [InlineData("a guest that does not answer in time keeps its layer, and only a second time in a row is replaced")]
    [InlineData("an older guest or a workspace that cannot be mounted is the command's error, never a heal")]
    [InlineData("a taken-over guest is stopped, its layer discarded, and never booted again by itself")]
    [InlineData("a stuck VMM is bounded, keeps its memory and gets no second child; a requested stop is not a crash")]
    [InlineData("a create that fails with its VMM stuck keeps its memory, and its key gets no second child")]
    [InlineData("a requested stop is not logged as an unasked end, even when its machine has a new VMM by then")]
    [InlineData("the status says the backend is a preview with no network; a checkpoint is made, and its command runs")]
    public async Task the_host_decides_for_a_microvm(string row)
    {
        switch (row)
        {
            case "the socket is made before the machine, on create and on wake": await SocketBeforeMachine(); break;
            case "a machine that booted before is stopped with its key, and a new host keeps it and wakes the same layer": await StoppedAcrossHosts(); break;
            case "only this backend's own looks are compared": await OwnLooksOnly(); break;
            case "a foreign key file is refused": await ForeignKey(); break;
            case "a VMM that exits before its guest answers is replaced once": await ExitBeforeHello(); break;
            case "a guest that does not answer in time keeps its layer, and only a second time in a row is replaced": await SlowHello(); break;
            case "an older guest or a workspace that cannot be mounted is the command's error, never a heal": await NeverAHeal(); break;
            case "a taken-over guest is stopped, its layer discarded, and never booted again by itself": await TakenOver(); break;
            case "a stuck VMM is bounded, keeps its memory and gets no second child; a requested stop is not a crash": await Stuck(); break;
            case "a create that fails with its VMM stuck keeps its memory, and its key gets no second child": await FailedCreateStuck(); break;
            case "a requested stop is not logged as an unasked end, even when its machine has a new VMM by then": await RequestedStopAfterReplacement(); break;
            case "the status says the backend is a preview with no network; a checkpoint is made, and its command runs": await Preview(); break;
            default: throw new ArgumentOutOfRangeException(nameof(row), row, "no such row");
        }
    }

    private static async Task SocketBeforeMachine()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);

        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        fake.Spawned[0].EgressSocketAtSpawn.ShouldBeTrue("the machine's VMM was spawned before its network socket was made");
        File.Exists(rig.Folders(key).BootSecretImage).ShouldBeFalse("the boot's secret is still on the host's disk after the guest answered");
        rig.Egress.SocketPath(key).ShouldBe(rig.Folders(key).EgressSocket);

        (await IdlePassAsync(rig, clock)).ShouldBe(1, "control: the idle machine did not go to sleep");
        File.Exists(rig.Folders(key).EgressSocket).ShouldBeFalse("control: the sleeping machine's socket was not closed");
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        fake.Spawned.Count.ShouldBe(2);
        fake.Spawned[1].EgressSocketAtSpawn.ShouldBeTrue("the machine was woken before its network socket was made again");
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task StoppedAcrossHosts()
    {
        var egress = SandboxEgressArgs.NewFolder();
        var prefix = VmRig.NewPrefix();
        var key = VmRig.NewKey(MachineKind.Person);
        string layer;
        await using (var first = await VmRig.FakeAsync(new FakeLauncher(), new SteppedClock(), egressFolder: egress, prefix: prefix))
        {
            (await first.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
            layer = await InodeAsync(first.Folders(key).LayerImage);
        }
        // The first host ended (its VMMs with it), as a service restart ends them.

        var fake = new FakeLauncher();
        await using var second = await VmRig.FakeAsync(fake, new SteppedClock(), egressFolder: egress, prefix: prefix);
        var listed = (await second.Backend.ListAsync(Ct)).ToList().ShouldHaveSingleItem();
        (listed.Key, listed.State).ShouldBe((key, MachineState.Stopped), "a machine that booted before, with no VMM, is not stopped with its key");
        await second.StartPassAsync();
        File.Exists(second.Folders(key).LayerImage).ShouldBeTrue("the start pass removed a kept machine that had booted before");

        (await second.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        fake.Spawned.ShouldHaveSingleItem("the kept machine was not woken");
        (await InodeAsync(second.Folders(key).LayerImage)).ShouldBe(layer, "the kept machine's layer was replaced");
        var running = (await second.Backend.ListAsync(Ct)).ToList().ShouldHaveSingleItem();
        (running.Key, running.State).ShouldBe((key, MachineState.Running), "a running machine is not listed with its key");
        second.Audit().ShouldBeEmpty();
    }

    private static async Task OwnLooksOnly()
    {
        await using var rig = await VmRig.FakeAsync(new FakeLauncher(), new SteppedClock());
        var key = VmRig.NewKey(MachineKind.Person);
        await rig.RunAsync(key, "true").WaitAsync(Bound, Ct);
        var want = new MachineWant(key, MachineKind.Person, Containers: false, Kept: true);

        var looked = (await rig.Backend.LookAsync(key, Ct)).ShouldNotBeNull();
        (await rig.Backend.DifferenceAsync(looked, want, rig.Backend.Begin(pass: false), Ct)).ShouldBeNull("control: the machine matches");
        (await rig.Backend.DifferenceAsync(looked, want with { Kind = MachineKind.Room }, rig.Backend.Begin(pass: false), Ct)).ShouldBe("profile");
        var listed = (await rig.Backend.ListAsync(Ct)).ToList().ShouldHaveSingleItem();
        await Should.ThrowAsync<ArgumentException>(() => rig.Backend.DifferenceAsync(listed, want, rig.Backend.Begin(pass: true), Ct));
        await Should.ThrowAsync<ArgumentException>(() => rig.Backend.DifferenceAsync(new MachineLook(looked.Id, key, MachineState.Running, null, 0), want,
            rig.Backend.Begin(pass: false), Ct));
        (await rig.Backend.DifferenceAsync((await rig.Backend.LookAgainAsync(listed, Ct)).ShouldNotBeNull(), want, rig.Backend.Begin(pass: true), Ct)).ShouldBeNull();

        // A new root image: a kept machine made from the old one differs by it; a pass that cannot read the image removes nothing for it.
        VmRig.WriteRootJson(rig.VmDirectory, "2222222222222222222222222222222222222222222222222222222222222222");
        (await rig.Backend.DifferenceAsync(looked, want, rig.Backend.Begin(pass: false), Ct)).ShouldBe("root image");
        File.WriteAllText(Path.Combine(MachineFolders.Shared(rig.VmDirectory), "root.json"), "{");
        (await rig.Backend.DifferenceAsync(looked, want, rig.Backend.Begin(pass: true), Ct)).ShouldBeNull();
        await Should.ThrowAsync<InvalidDataException>(() => rig.Backend.DifferenceAsync(looked, want, rig.Backend.Begin(pass: false), Ct));
    }

    private static async Task ForeignKey()
    {
        var fake = new FakeLauncher();
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        folders.Create();
        var other = VmRig.NewKey(MachineKind.Person);
        File.WriteAllText(folders.KeyFile, other);

        await Should.ThrowAsync<ForeignMachineFolderException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct));

        fake.Spawned.ShouldBeEmpty("a machine was booted in another key's folder");
        File.Exists(folders.WorkspaceImage).ShouldBeFalse("a workspace was made in another key's folder");
        File.ReadAllText(folders.KeyFile).ShouldBe(other);
        (await rig.Backend.ListAsync(Ct)).ShouldBeEmpty("another key's folder was listed as this one's");

        // A removal that names no key is not a licence to delete another's layer and record: the folder's own key says whose it is.
        File.WriteAllText(folders.LayerImage, "layer");
        File.WriteAllText(folders.RecordFile, "record");
        (await rig.Backend.RemoveAsync(folders.Id16, null)).ShouldBeTrue();
        File.Exists(folders.LayerImage).ShouldBeTrue("a removal with no key deleted the layer of a folder that is not this key's");
        File.Exists(folders.RecordFile).ShouldBeTrue("a removal with no key deleted the record of a folder that is not this key's");
        (await rig.Backend.Workspaces.KeysAsync(Ct)).ShouldBeEmpty();
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task ExitBeforeHello()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);
        await AsleepAsync(rig, clock, key);
        var layer = await InodeAsync(rig.Folders(key).LayerImage);

        // The next boot's guest cannot come up: its VMM exits by itself before the agent answers.
        var booted = fake.Spawned.Count;
        fake.Configure = v =>
        {
            IdleAnswer(v);
            if (fake.Spawned.Count == booted) v.DieOnConnect = n => n == 0;
        };
        var result = await rig.RunAsync(key, "true").WaitAsync(Bound, Ct);

        result.End.ShouldBe(RunEnd.Exited, "a machine whose VMM exited before its guest answered was not replaced");
        fake.Spawned.Count.ShouldBe(booted + 2, "the machine was not replaced exactly once");
        (await InodeAsync(rig.Folders(key).LayerImage)).ShouldNotBe(layer, "control: the replacement has a new layer");
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task SlowHello()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);
        await AsleepAsync(rig, clock, key);
        var layer = await InodeAsync(rig.Folders(key).LayerImage);

        // One boot whose guest is alive and does not answer: the command's error, the VMM ended, the layer kept.
        await SilentWakeAsync(rig, fake, clock, key);
        (await InodeAsync(rig.Folders(key).LayerImage)).ShouldBe(layer, "a guest that did not answer in time cost the machine its layer");

        // The next boot answers: the same layer.
        Idle(fake);
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        (await InodeAsync(rig.Folders(key).LayerImage)).ShouldBe(layer);

        // Two in a row (F16): the second is a machine that cannot start, and it is replaced.
        (await IdlePassAsync(rig, clock)).ShouldBe(1);
        await SilentWakeAsync(rig, fake, clock, key);
        (await InodeAsync(rig.Folders(key).LayerImage)).ShouldBe(layer, "control: the first time is not a heal");
        var spawned = fake.Spawned.Count;
        fake.Configure = v =>
        {
            IdleAnswer(v);
            if (fake.Spawned.Count == spawned) v.Reply = HelloReply.Silent;
        };
        var run = rig.RunAsync(key, "true");
        await Spawned(fake, spawned).HelloConnected.Task.WaitAsync(Bound, Ct);
        clock.Advance(MicroVmBackend.HelloTimeout);
        (await run.WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited, "the second boot in a row that did not answer was not replaced");
        (await InodeAsync(rig.Folders(key).LayerImage)).ShouldNotBe(layer, "the second boot in a row that did not answer was not replaced");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>A wake whose guest is alive and silent: the command fails at the Hello's bound, and its VMM is ended before that.</summary>
    private static async Task SilentWakeAsync(VmRig rig, FakeLauncher fake, SteppedClock clock, string key)
    {
        var spawned = fake.Spawned.Count;
        fake.Configure = v =>
        {
            IdleAnswer(v);
            v.Reply = HelloReply.Silent;
        };
        var run = rig.RunAsync(key, "true");
        await Spawned(fake, spawned).HelloConnected.Task.WaitAsync(Bound, Ct);
        (await Task.WhenAny(run, Task.Delay(Quiet, Ct))).ShouldNotBe(run, "the boot gave up before its Hello's bound");
        clock.Advance(MicroVmBackend.HelloTimeout);
        (await Should.ThrowAsync<TimeoutException>(() => run.WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.NoAnswer);
        fake.Spawned[spawned].Exited.IsCompleted.ShouldBeTrue("the silent guest's VMM was left running");
        fake.Spawned.Count.ShouldBe(spawned + 1, "a guest that did not answer in time was replaced");
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task NeverAHeal()
    {
        foreach (var (reply, protocol, sentence) in new[]
        {
            (HelloReply.Unmountable, GuestWire.Version, MicroVmBackend.Unmountable),
            (HelloReply.Bound, GuestWire.Version + 1, RootImage.Outdated),
        })
        {
            var fake = Idle(new FakeLauncher());
            var clock = new SteppedClock();
            await using var rig = await VmRig.FakeAsync(fake, clock);
            var key = VmRig.NewKey(MachineKind.Person);
            await AsleepAsync(rig, clock, key);
            var layer = await InodeAsync(rig.Folders(key).LayerImage);
            fake.Configure = v =>
            {
                IdleAnswer(v);
                (v.Reply, v.Protocol) = (reply, protocol);
            };
            var spawned = fake.Spawned.Count;

            (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(sentence);

            fake.Spawned.Count.ShouldBe(spawned + 1, $"a guest that said {sentence} was healed");
            (await InodeAsync(rig.Folders(key).LayerImage)).ShouldBe(layer, $"a guest that said {sentence} cost the machine its layer");
            fake.Spawned[^1].Exited.IsCompleted.ShouldBeTrue("the start threw with its VMM running");
            rig.Audit().ShouldBeEmpty();
        }
    }

    /// <summary>
    /// The plan's row 17: a guest bound by someone else first is a takeover. The machine is stopped, its layer and record are discarded
    /// by the backend itself, <c>host/compromised</c> is written, one loud line is logged, and the status names the key; the next
    /// command, and the first of a host started after a restart, get the sentence and boot nothing. Removing the file lets the key start
    /// again, with a fresh layer and the same workspace.
    /// </summary>
    private static async Task TakenOver()
    {
        var egress = SandboxEgressArgs.NewFolder();
        var prefix = VmRig.NewPrefix();
        var key = VmRig.NewKey(MachineKind.Person);
        string workspace;
        try
        {
            var fake = Idle(new FakeLauncher());
            var clock = new SteppedClock();
            await using (var rig = await VmRig.FakeAsync(fake, clock, egressFolder: egress, prefix: prefix))
            {
                await AsleepAsync(rig, clock, key);
                var folders = rig.Folders(key);
                workspace = await InodeAsync(folders.WorkspaceImage);
                fake.Configure = v =>
                {
                    IdleAnswer(v);
                    v.Reply = HelloReply.AlreadyBound;
                };
                var spawned = fake.Spawned.Count;

                (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);

                fake.Spawned.Count.ShouldBe(spawned + 1, "a taken-over machine was booted again by itself");
                fake.Spawned[^1].Exited.IsCompleted.ShouldBeTrue("the taken-over machine's VMM was left running");
                File.Exists(folders.LayerImage).ShouldBeFalse("the taken-over machine's layer was kept");
                File.Exists(folders.RecordFile).ShouldBeFalse("the taken-over machine's record was kept");
                File.Exists(folders.WorkspaceImage).ShouldBeTrue("the taken-over machine's workspace was deleted");
                File.Exists(folders.CompromisedFile).ShouldBeTrue("the quarantine was not written to disk");
                rig.Log.Lines.Count(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Error && l.Text.Contains("taken over", StringComparison.Ordinal))
                    .ShouldBe(1, "a takeover was not one loud line");
                (await rig.Runner.StatusAsync(Ct)).Warnings.ShouldContain(MicroVmBackend.QuarantinedWarning(key, folders.CompromisedFile));

                // Its next command gets the sentence and boots nothing.
                Idle(fake);
                (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);
                fake.Spawned.Count.ShouldBe(spawned + 1, "a taken-over machine was booted again by itself");
                rig.Audit().ShouldBeEmpty();
            }

            // A restart: a new host with the same folders boots nothing for the key either.
            var after = new FakeLauncher();
            await using (var second = await VmRig.FakeAsync(Idle(after), new SteppedClock(), egressFolder: egress, prefix: prefix))
            {
                var folders = second.Folders(key);
                (await second.Runner.StatusAsync(Ct)).Warnings.ShouldContain(MicroVmBackend.QuarantinedWarning(key, folders.CompromisedFile),
                    "after a restart the status did not name the quarantined key");
                (await Should.ThrowAsync<InvalidOperationException>(() => second.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);
                after.Spawned.ShouldBeEmpty("a quarantined key was booted again after a restart");

                // The administrator removes the file: the key starts again, with a fresh layer and its own workspace.
                File.Delete(folders.CompromisedFile);
                (await second.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited, "a released key did not start again");
                after.Spawned.ShouldHaveSingleItem();
                File.Exists(folders.LayerImage).ShouldBeTrue("the released key's machine has no layer");
                (await InodeAsync(folders.WorkspaceImage)).ShouldBe(workspace, "the released key's workspace is not the one it had");
                (await second.Runner.StatusAsync(Ct)).Warnings.ShouldNotContain(w => w.Contains(key, StringComparison.Ordinal), "a released key is still named as quarantined");
                second.Audit().ShouldBeEmpty();
            }
        }
        finally
        {
            Directory.Delete(egress, recursive: true);
        }
    }

    private static async Task Stuck()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);

        // A requested stop (an idle sleep) is logged as Requested, never as an end the backend did not ask for.
        var key = VmRig.NewKey(MachineKind.Person);
        await AsleepAsync(rig, clock, key);
        rig.Log.Lines.ShouldContain(l => l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("ended: Requested", StringComparison.Ordinal),
            "the requested stop was not logged as Requested");
        rig.Log.Lines.ShouldNotContain(l => l.Text.Contains(key, StringComparison.Ordinal) && (l.Text.Contains("Exited", StringComparison.Ordinal)
            || l.Text.Contains("Killed", StringComparison.Ordinal)), "a requested stop was logged as an end nobody asked for");

        // A VMM that is never reaped once killed, and whose guest does not power off.
        var stuck = VmRig.NewKey(MachineKind.Person);
        fake.Configure = v =>
        {
            IdleAnswer(v);
            v.NeverReaps = true;
            var answer = v.Answer;
            v.Answer = e => e.IsGuestSleep ? Task.FromResult(e.Done.TrySetResult()) : answer(e);
        };
        (await rig.RunAsync(stuck, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        var vmm = fake.Spawned[^1];
        try
        {
            await StuckVmmAsync(rig, fake, clock, stuck, vmm);
        }
        finally
        {
            // Whatever the row found (a second VMM spawned for the key included), every reap comes at last, so the rig's own end is not held.
            foreach (var spawned in fake.Spawned) spawned.ReapNow();
        }
        (await rig.Backend.LookAsync(stuck, Ct))!.State.ShouldBe(MachineState.Stopped, "control: once reaped, the key's machine is stopped");
        // The stuck VMM's reap came at last: its process handle goes then (nothing else would let go of it).
        var until = Stopwatch.StartNew();
        while (!vmm.Disposed && until.Elapsed < Bound) await Task.Delay(10, Ct);
        vmm.Disposed.ShouldBeTrue("a stuck VMM that was reaped at last kept its process handle");
    }

    private static async Task StuckVmmAsync(VmRig rig, FakeLauncher fake, SteppedClock clock, string stuck, FakeVmm vmm)
    {
        var spawned = fake.Spawned.Count;
        clock.Advance(TimeSpan.FromSeconds(rig.Settings.IdleSeconds + 1));
        var pass = rig.Machines.ReapIdleAsync(Ct);
        (await StepUntilAsync(clock, pass, MicroVmBackend.RemoveTimeout + TimeSpan.FromSeconds(2))).ShouldBeTrue("the stop of a stuck VMM was not bounded");
        (await pass).ShouldBe(0, "a stuck machine was said to be asleep");
        vmm.Killed.ShouldBeTrue("control: the VMM was killed past guest-sleep's grace");
        rig.Machines.Admission.Keys().ShouldContain(stuck, "a stuck machine lost its memory");
        (await rig.Backend.LookAsync(stuck, Ct))!.State.ShouldBe(MachineState.Running, "a stuck machine was not counted as running");
        rig.Log.Lines.ShouldContain(l => l.Text.Contains(stuck, StringComparison.Ordinal) && l.Text.Contains("stuck", StringComparison.Ordinal));

        // No second child for its key, whatever is asked.
        var id = rig.Folders(stuck).Id16;
        var want = new MachineWant(stuck, MachineKind.Person, false, true);
        await Should.ThrowAsync<InvalidOperationException>(() => rig.Backend.StartAsync(id, want, rig.Backend.Begin(false), Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => rig.Backend.CreateAsync(want, rig.Backend.Begin(false), () => Task.CompletedTask, Ct));
        var remove = rig.Backend.RemoveAsync(id, stuck);
        (await StepUntilAsync(clock, remove, MicroVmBackend.ReapWait + TimeSpan.FromSeconds(1))).ShouldBeTrue("the removal of a stuck VMM was not bounded");
        (await remove).ShouldBeFalse("the removal of a stuck VMM was said to be done");
        File.Exists(rig.Folders(stuck).LayerImage).ShouldBeTrue("a stuck machine's layer was deleted under its VMM");
        var dispose = rig.Backend.DisposeAsync().AsTask();
        (await StepUntilAsync(clock, dispose, MicroVmBackend.ReapWait + TimeSpan.FromSeconds(1))).ShouldBeTrue("the service's end waited on a stuck VMM");
        fake.Spawned.Count.ShouldBe(spawned, "a second VMM was spawned for a stuck machine's key");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// A create whose guest never answers and whose killed VMM is never reaped (a process stuck in the kernel): the create throws, and
    /// the VMM, which still runs, keeps its memory. Neither the host's next command nor the backend's own create gives its key a
    /// second child, or touches the layer under it.
    /// </summary>
    private static async Task FailedCreateStuck()
    {
        var fake = new FakeLauncher
        {
            Configure = v =>
            {
                v.Reply = HelloReply.Silent;
                v.NeverReaps = true;
                v.Answer = e => e.IsGuestSleep ? Task.FromResult(e.Done.TrySetResult()) : FakeVmm.DefaultAnswer(e);
            },
        };
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);
        try
        {
            var first = rig.RunAsync(key, "true");
            await Spawned(fake, 0).HelloConnected.Task.WaitAsync(Bound, Ct);
            (await Task.WhenAny(first, Task.Delay(Quiet, Ct))).ShouldNotBe(first, "the boot gave up before its Hello's bound");
            clock.Advance(MicroVmBackend.HelloTimeout);
            (await StepUntilAsync(clock, first, MicroVmBackend.ReapWait + TimeSpan.FromSeconds(2))).ShouldBeTrue("the failed create of a stuck VMM was not bounded");
            (await Should.ThrowAsync<TimeoutException>(() => first)).Message.ShouldBe(MicroVmBackend.NoAnswer);
            fake.Spawned[0].Killed.ShouldBeTrue("control: the silent guest's VMM was killed");
            fake.Spawned[0].Exited.IsCompleted.ShouldBeFalse("control: the killed VMM was reaped (it is meant to be stuck)");
            (await rig.Backend.LookAsync(key, Ct))!.State.ShouldBe(MachineState.Running, "control: the stuck VMM does not count as running");
            rig.Audit().ShouldBeEmpty("a stuck VMM left by a failed create runs with no memory reserved");
            rig.Machines.Admission.Keys().ShouldBe([key]);

            // The key's next command finds the machine running and cannot remove it: its memory is held, and nothing is made beside it.
            var second = rig.RunAsync(key, "true");
            (await StepUntilAsync(clock, second, MicroVmBackend.ReapWait + TimeSpan.FromSeconds(2))).ShouldBeTrue("the removal of a stuck VMM was not bounded");
            (await Should.ThrowAsync<InvalidOperationException>(() => second)).Message.ShouldBe(WorkspaceMachines.PreemptFailed);
            rig.Audit().ShouldBeEmpty("the next command left the stuck VMM running with no memory reserved");
            fake.Spawned.Count.ShouldBe(1, "a second VMM was spawned for a key whose first is not reaped");

            // The backend itself refuses a create for it, at once and before it touches anything: no layer is made under the live VMM.
            var want = new MachineWant(key, MachineKind.Person, false, true);
            var create = rig.Backend.CreateAsync(want, rig.Backend.Begin(false), () => Task.CompletedTask, Ct);
            (await Task.WhenAny(create, Task.Delay(Quiet, Ct))).ShouldBe(create, "a create for a key whose VMM is not reaped went on to boot another");
            (await Should.ThrowAsync<InvalidOperationException>(() => create)).Message.ShouldBe(MicroVmBackend.AlreadyRunning);
            fake.Spawned.Count.ShouldBe(1, "a second VMM was spawned for a key whose first is not reaped");
            File.Exists(rig.Folders(key).LayerImage).ShouldBeFalse("a layer was made under a VMM that is still alive");
            rig.Audit().ShouldBeEmpty();
        }
        finally
        {
            foreach (var v in fake.Spawned) v.ReapNow();
        }
    }

    /// <summary>
    /// A machine is put to sleep (a requested end) and woken at once; the old VMM's end is logged only after the new one has started.
    /// The line is still <c>Requested</c>: whether a VMM's end was asked for belongs to that VMM, not to its machine's latest one.
    /// </summary>
    private static async Task RequestedStopAfterReplacement()
    {
        var hold = new EndLoggedHold();
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock, hold);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);

        hold.Arm();
        (await IdlePassAsync(rig, clock)).ShouldBe(1, "control: the idle machine did not go to sleep");
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        fake.Spawned.Count.ShouldBe(2, "control: the sleeping machine was not woken with a new VMM");
        rig.Log.Lines.ShouldNotContain(l => l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("ended", StringComparison.Ordinal),
            "control: the old VMM's end was logged before the hold was let go");

        hold.Release();
        var line = () => rig.Log.Lines.Where(l => l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("ended", StringComparison.Ordinal)).ToList();
        var until = Stopwatch.StartNew();
        while (line().Count == 0 && until.Elapsed < Bound) await Task.Delay(10, Ct);
        var ends = line();
        ends.Count.ShouldBe(1, "the old VMM's end was not logged once");
        ends[0].Text.Contains("ended: Requested", StringComparison.Ordinal).ShouldBeTrue("a requested stop was logged as an end nobody asked for, after a new VMM had started: " + ends[0].Text);
        ends[0].Level.ShouldBe(Microsoft.Extensions.Logging.LogLevel.Information);
        rig.Audit().ShouldBeEmpty();
    }

    private static async Task Preview()
    {
        var fake = new FakeLauncher();
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock(), freeBytes: _ => 100L << 30);
        var key = VmRig.NewKey(MachineKind.Person);

        var checkpoint = CheckpointId.ForTurn(Guid.NewGuid());
        var result = await rig.Runner.RunAsync(Spec(key) with { Checkpoint = checkpoint }, Ct).WaitAsync(Bound, Ct);

        result.End.ShouldBe(RunEnd.Exited, "a command with a checkpoint did not run");
        result.Checkpoint.ShouldBe(CheckpointState.Created, "a microVM's checkpoint was not made");
        (await rig.Backend.Workspaces.HasAsync(key, checkpoint, Timeout, Ct)).ShouldBeTrue("the undo point is not there");
        (await rig.Backend.Workspaces.HasAsync(key, CheckpointId.ForTurn(Guid.NewGuid()), Timeout, Ct)).ShouldBeFalse();
        var status = await rig.Runner.StatusAsync(Ct);
        status.Warnings.ShouldNotContain(w => w.Contains("undo", StringComparison.OrdinalIgnoreCase), "the status still says there is no undo");
        status.Warnings.ShouldNotContain(w => w.Contains("network", StringComparison.OrdinalIgnoreCase), "the status still says there is no network");
        status.ImagePresent.ShouldBeTrue("control: the root image is there");
        rig.Audit().ShouldBeEmpty();
    }

    // ------------------------------------------------------------------------------------------------- quarantine and shutdown

    [Theory]
    [InlineData("a link in the socket folder is never followed, and quarantines the machine")]
    [InlineData("the agent's socket is opened as itself: a link swapped in after the scan, or something that is not a socket, is refused")]
    [InlineData("a quarantine cut short by a crash is finished at the next refusal: the old layer never boots, and a released key starts fresh")]
    [InlineData("the quarantine is on disk before the layer and the record go")]
    [InlineData("nothing is sent to a quarantined machine whose VMM is stuck")]
    [InlineData("a quarantine that cannot be written is kept until the restart")]
    [InlineData("deleting a quarantined workspace removes its quarantine with it")]
    [InlineData("a create whose socket cannot be made leaves no layer")]
    [InlineData("the service's end ends a VMM a boot spawned meanwhile, and spawns nothing after")]
    public async Task the_backend_guards_its_machines(string row)
    {
        switch (row)
        {
            case "a link in the socket folder is never followed, and quarantines the machine": await LinksInSock(); break;
            case "the agent's socket is opened as itself: a link swapped in after the scan, or something that is not a socket, is refused": await AgentSocketAsItself(); break;
            case "a quarantine cut short by a crash is finished at the next refusal: the old layer never boots, and a released key starts fresh": await CrashAfterMarker(); break;
            case "the quarantine is on disk before the layer and the record go": await MarkerBeforeDeletes(); break;
            case "nothing is sent to a quarantined machine whose VMM is stuck": await NothingToAStuckQuarantine(); break;
            case "a quarantine that cannot be written is kept until the restart": await UnsavedQuarantine(); break;
            case "deleting a quarantined workspace removes its quarantine with it": await DeleteQuarantined(); break;
            case "a create whose socket cannot be made leaves no layer": await SocketFailureLeavesNoLayer(); break;
            case "the service's end ends a VMM a boot spawned meanwhile, and spawns nothing after": await EndDuringBoot(); break;
            default: throw new ArgumentOutOfRangeException(nameof(row), row, "no such row");
        }
    }

    /// <summary>
    /// The plan's row 16, on stand-in VMMs that "escape" by planting links in their own <c>sock/</c> (cloud-hypervisor's landlock lets
    /// a VMM write there): the egress socket swapped for a link to a file outside, a stale <c>v</c> that is a link, a <c>v</c>
    /// swapped for a link to another listener, and the folder itself swapped for a link to a folder with a listener of its own. In
    /// each case the service neither follows the link (the file is unchanged, the other listener is never reached) nor boots or
    /// keeps the machine: it is quarantined.
    /// </summary>
    private static async Task LinksInSock()
    {
        var outside = Path.Join("/tmp", "mstest-out-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(outside);
        try
        {
            var fake = Idle(new FakeLauncher());
            var clock = new SteppedClock();
            await using var rig = await VmRig.FakeAsync(fake, clock);
            var target = Path.Join(outside, "target");
            File.WriteAllText(target, "keep");
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            // The running machine's egress socket becomes a link to a file outside: the next command's exec finds it.
            var running = VmRig.NewKey(MachineKind.Person);
            (await rig.RunAsync(running, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
            var folders = rig.Folders(running);
            File.Delete(folders.EgressSocket);
            File.CreateSymbolicLink(folders.EgressSocket, target);
            await ShouldBeQuarantinedAsync(rig, fake, running, spawns: 0);
            fake.Spawned[^1].Exited.IsCompleted.ShouldBeTrue("a machine quarantined under a command kept its VMM");

            // A sleeping machine's stale v is a link: its wake boots nothing.
            var asleep = VmRig.NewKey(MachineKind.Person);
            await AsleepAsync(rig, clock, asleep);
            folders = rig.Folders(asleep);
            Directory.CreateDirectory(folders.Sock);
            File.CreateSymbolicLink(folders.VsockSocket, target);
            await ShouldBeQuarantinedAsync(rig, fake, asleep, spawns: 0);

            // A running machine's v is swapped for a link to another listener, and then (another machine) its whole socket folder for
            // a link to a folder with a listener named v: the service connects to neither.
            using var decoy = Decoy(Path.Join(outside, "v"));
            var swapped = VmRig.NewKey(MachineKind.Person);
            (await rig.RunAsync(swapped, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
            folders = rig.Folders(swapped);
            File.Delete(folders.VsockSocket);
            File.CreateSymbolicLink(folders.VsockSocket, decoy.Path);
            await ShouldBeQuarantinedAsync(rig, fake, swapped, spawns: 0);

            var moved = VmRig.NewKey(MachineKind.Person);
            (await rig.RunAsync(moved, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
            folders = rig.Folders(moved);
            Directory.Move(folders.Sock, folders.Sock + ".gone");
            Directory.CreateSymbolicLink(folders.Sock, outside);
            await ShouldBeQuarantinedAsync(rig, fake, moved, spawns: 0);
            File.Delete(folders.Sock);
            Directory.Delete(folders.Sock + ".gone", recursive: true);

            decoy.Accepted.ShouldBe(0, "the service connected through a link in a machine's socket folder");
            File.ReadAllText(target).ShouldBe("keep", "a file a link named was changed");
            File.GetUnixFileMode(target).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite, "the mode of a file a link named was changed");
            rig.Audit().ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Theory]
    [InlineData("a takeover at a wake")]
    [InlineData("a takeover at a create")]
    [InlineData("a takeover under a command")]
    public async Task a_quarantined_key_keeps_no_network_socket(string row)
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        switch (row)
        {
            case "a takeover at a wake":
                await AsleepAsync(rig, clock, key);
                fake.Configure = v =>
                {
                    IdleAnswer(v);
                    v.Reply = HelloReply.AlreadyBound;
                };
                (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);
                break;
            case "a takeover at a create":
                fake.Configure = v =>
                {
                    IdleAnswer(v);
                    v.Reply = HelloReply.AlreadyBound;
                };
                (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);
                break;
            case "a takeover under a command":
                (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
                rig.Egress.IsListening(key).ShouldBeTrue("control: the running machine has its socket");
                File.Delete(folders.EgressSocket);
                File.CreateSymbolicLink(folders.EgressSocket, "/nonexistent");
                await ShouldBeQuarantinedAsync(rig, fake, key, spawns: 0);
                // The exec found the link and ended the machine: nothing lists it any more, and the socket is the pass's to close.
                clock.Advance(TimeSpan.FromSeconds(rig.Settings.IdleSeconds + 1));
                await rig.Machines.ReapIdleAsync(Ct);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(row), row, "no such row");
        }

        File.Exists(folders.CompromisedFile).ShouldBeTrue("control: the machine was not quarantined");
        fake.Spawned[^1].Exited.IsCompleted.ShouldBeTrue("control: the quarantined machine's VMM runs on");
        rig.Egress.IsListening(key).ShouldBeFalse("a quarantined key's network socket is still listening");
        Directory.Exists(folders.Sock).ShouldBeFalse("a quarantined key's socket folder was left");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>The key's next command gets the takeover's sentence; the machine is quarantined (its file, no layer, no record), and nothing more is spawned.</summary>
    private static async Task ShouldBeQuarantinedAsync(VmRig rig, FakeLauncher fake, string key, int spawns)
    {
        var before = fake.Spawned.Count;
        (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message
            .ShouldBe(MicroVmBackend.TakenOver, "a link in the machine's socket folder was not taken for a takeover");
        fake.Spawned.Count.ShouldBe(before + spawns, "a machine with a link in its socket folder was booted");
        var folders = rig.Folders(key);
        File.Exists(folders.CompromisedFile).ShouldBeTrue("a link in the machine's socket folder did not quarantine it");
        File.Exists(folders.LayerImage).ShouldBeFalse("a quarantined machine kept its layer");
        File.Exists(folders.RecordFile).ShouldBeFalse("a quarantined machine kept its record");
    }

    /// <summary>
    /// The agent's socket <c>v</c> is opened as itself, and what the service connects to is that descriptor: a <c>v</c> swapped for a
    /// link after the folder's scan (the window <c>connect(2)</c> by name leaves open) is refused, never followed to the listener the
    /// link names, and so is a <c>v</c> that is not a socket. A <c>v</c> not there yet is the VMM's to make: not an error of tampering.
    /// </summary>
    private static async Task AgentSocketAsItself()
    {
        var dir = Path.Join("/tmp", "mstest-sock-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var folders = MachineFolders.For(dir, VmRig.NewPrefix(), VmRig.NewKey(MachineKind.Person));
            Directory.CreateDirectory(folders.Sock);
            using var decoy = Decoy(Path.Join(dir, "decoy"));
            using var sockets = VmSockets.Open(folders);

            Should.Throw<FileNotFoundException>(sockets.OpenAgent, "a VMM that has not made its socket yet is not tampering");

            // Control: a socket named v is opened and connected to (the stand-in closes the connection, which is an IOException).
            using (var real = Decoy(folders.VsockSocket))
            {
                using (var agent = sockets.OpenAgent())
                {
                    // The window between the open and the connect: v becomes a link to the other listener. The connection still
                    // reaches the socket that was opened.
                    File.Delete(folders.VsockSocket);
                    File.CreateSymbolicLink(folders.VsockSocket, decoy.Path);
                    await Should.ThrowAsync<IOException>(() => agent.ConnectAsync(Ct));
                    var waited = Stopwatch.StartNew();
                    while (real.Accepted == 0 && waited.Elapsed < Bound) await Task.Delay(10, Ct);
                    real.Accepted.ShouldBe(1, "control: the connection did not reach the socket that was opened");
                    decoy.Accepted.ShouldBe(0, "a link swapped in for v between the open and the connect was followed");
                }

                // The scan is done (the folder is open): a v that is a link now is not opened.
                Should.Throw<SockTamperedException>(sockets.OpenAgent, "a link swapped in for v after the scan was followed");
                decoy.Accepted.ShouldBe(0, "the service connected through a link swapped in for v");

                // Then a file that is not a socket.
                File.Delete(folders.VsockSocket);
                File.WriteAllText(folders.VsockSocket, "not a socket");
                Should.Throw<SockTamperedException>(sockets.OpenAgent, "a v that is not a socket was opened as the agent's");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// A quarantine cut short: the marker is on disk but the layer and the record are still there (a crash between the marker and the
    /// deletes, or an unlink that failed). After a restart the key is refused on every path (a wake of the machine with a record, a
    /// create of the one without), and the refusal finishes the deletes; once the administrator removes the marker the key starts on a
    /// fresh layer, never the taken-over one (identity and content both differ).
    /// </summary>
    private static async Task CrashAfterMarker()
    {
        var egress = SandboxEgressArgs.NewFolder();
        var prefix = VmRig.NewPrefix();
        var woken = VmRig.NewKey(MachineKind.Person);
        var created = VmRig.NewKey(MachineKind.Person);
        var taken = "TAKEN-OVER-GUEST-WROTE-THIS"u8.ToArray();
        string wokenLayer, createdLayer;
        try
        {
            var fake = Idle(new FakeLauncher());
            var clock = new SteppedClock();
            await using (var rig = await VmRig.FakeAsync(fake, clock, egressFolder: egress, prefix: prefix))
            {
                await AsleepAsync(rig, clock, woken);
                await AsleepAsync(rig, clock, created);
                foreach (var key in new[] { woken, created })
                {
                    var folders = rig.Folders(key);
                    await using (var layer = new FileStream(folders.LayerImage, FileMode.Open, FileAccess.Write)) await layer.WriteAsync(taken, Ct);
                    MachineQuarantine.Write(folders, DateTimeOffset.UtcNow, "planted by the test");
                }
                wokenLayer = await InodeAsync(rig.Folders(woken).LayerImage);
                createdLayer = await InodeAsync(rig.Folders(created).LayerImage);
                // The second one crashed between its two deletes: no record, the layer still there.
                File.Delete(rig.Folders(created).RecordFile);
            }

            var after = new FakeLauncher();
            await using (var second = await VmRig.FakeAsync(Idle(after), new SteppedClock(), egressFolder: egress, prefix: prefix))
            {
                foreach (var key in new[] { woken, created })
                {
                    var folders = second.Folders(key);
                    (await Should.ThrowAsync<InvalidOperationException>(() => second.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);
                    after.Spawned.ShouldBeEmpty("a quarantined key was booted after a restart");
                    File.Exists(folders.LayerImage).ShouldBeFalse("a refused key kept the layer a quarantine should have removed");
                    File.Exists(folders.RecordFile).ShouldBeFalse("a refused key kept the record a quarantine should have removed");
                    File.Exists(folders.CompromisedFile).ShouldBeTrue("control: the refusal removed the marker");
                }

                foreach (var (key, old) in new[] { (woken, wokenLayer), (created, createdLayer) })
                {
                    var folders = second.Folders(key);
                    File.Delete(folders.CompromisedFile);
                    (await second.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited, "a released key did not start again");
                    (await InodeAsync(folders.LayerImage)).ShouldNotBe(old, "a released key booted the layer of the machine that was taken over");
                    var head = new byte[taken.Length];
                    await using (var layer = new FileStream(folders.LayerImage, FileMode.Open, FileAccess.Read)) await layer.ReadExactlyAsync(head, Ct);
                    head.ShouldNotBe(taken, "a released key's layer holds what the taken-over guest wrote");
                }
                after.Spawned.Count.ShouldBe(2);
                second.Audit().ShouldBeEmpty();
            }
        }
        finally
        {
            Directory.Delete(egress, recursive: true);
        }
    }

    /// <summary>
    /// A takeover writes <c>host/compromised</c> before it deletes anything: a crash in between leaves a refused key, never a machine
    /// that boots (with the marker written last, the same crash would leave the taken-over layer to boot). The order is read from the
    /// folder's change notifications, which one watcher receives in the order the kernel made them.
    /// </summary>
    private static async Task MarkerBeforeDeletes()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);
        await AsleepAsync(rig, clock, key);
        var folders = rig.Folders(key);
        var seen = new List<string>();
        void Note(string? name, string what)
        {
            if (Path.GetFileName(name) is { } file && file == what) lock (seen) seen.Add(what);
        }
        using var watcher = new FileSystemWatcher(folders.Root) { IncludeSubdirectories = true, EnableRaisingEvents = false };
        watcher.Created += (_, e) => Note(e.Name, "compromised");
        watcher.Renamed += (_, e) => Note(e.Name, "compromised");
        watcher.Deleted += (_, e) => { Note(e.Name, "layer.img"); Note(e.Name, "machine.json"); };
        watcher.EnableRaisingEvents = true;
        fake.Configure = v =>
        {
            IdleAnswer(v);
            v.Reply = HelloReply.AlreadyBound;
        };

        await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct));

        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < Bound)
        {
            lock (seen) if (seen.Contains("compromised") && seen.Contains("layer.img") && seen.Contains("machine.json")) break;
            await Task.Delay(20, Ct);
        }
        string[] order;
        lock (seen) order = [.. seen];
        order.ShouldContain("compromised", "control: the marker was not seen");
        order.ShouldContain("layer.img", "control: the layer's delete was not seen");
        order.ShouldContain("machine.json", "control: the record's delete was not seen");
        order.First(n => n is "compromised" or "layer.img" or "machine.json").ShouldBe("compromised", "the layer or the record went before the quarantine was written");
        Array.IndexOf(order, "compromised").ShouldBeLessThan(Array.IndexOf(order, "layer.img"));
        Array.IndexOf(order, "compromised").ShouldBeLessThan(Array.IndexOf(order, "machine.json"));
    }

    /// <summary>
    /// A takeover whose VMM is never reaped once killed: the machine is quarantined but still counts as running, and its stand-in
    /// still listens. An exec asked of the backend for it is refused with the sentence, and the guest gets no connection.
    /// </summary>
    private static async Task NothingToAStuckQuarantine()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);
        await AsleepAsync(rig, clock, key);
        fake.Configure = v =>
        {
            IdleAnswer(v);
            v.Reply = HelloReply.AlreadyBound;
            v.NeverReaps = true;
        };
        try
        {
            var run = rig.RunAsync(key, "true");
            (await StepUntilAsync(clock, run, MicroVmBackend.ReapWait + TimeSpan.FromSeconds(2))).ShouldBeTrue("a takeover with a stuck VMM was not bounded");
            (await Should.ThrowAsync<InvalidOperationException>(() => run)).Message.ShouldBe(MicroVmBackend.TakenOver);
            var vmm = fake.Spawned[^1];
            (vmm.Killed, vmm.Exited.IsCompleted).ShouldBe((true, false), "control: the taken-over VMM is not stuck");
            var connects = vmm.Connections;

            var refused = await Should.ThrowAsync<MachineExecRefusedException>(() =>
                rig.Backend.PrepareExecAsync(rig.Folders(key).Id16, ExecUser.Agent, ["true"], ExecKind.Command, Ct, null));
            refused.InnerException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe(MicroVmBackend.TakenOver);
            vmm.Connections.ShouldBe(connects, "an exec was sent to a quarantined machine");

            // The service's own execs (guest-busy here; guest-sleep takes the same way in) are refused the same, and send nothing.
            var busy = await Should.ThrowAsync<MachineExecRefusedException>(() => rig.Backend.OnlyInfrastructureAsync(rig.Folders(key).Id16, Ct));
            busy.InnerException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe(MicroVmBackend.TakenOver);
            vmm.Connections.ShouldBe(connects, "a service exec was sent to a quarantined machine");
        }
        finally
        {
            foreach (var v in fake.Spawned) v.ReapNow();
        }
    }

    /// <summary>
    /// A takeover whose <c>host/compromised</c> cannot be written (the folder is read-only here): the key is refused all the same until
    /// the service restarts, and the log says why.
    /// </summary>
    private static async Task UnsavedQuarantine()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);
        await AsleepAsync(rig, clock, key);
        var folders = rig.Folders(key);
        fake.Configure = v =>
        {
            IdleAnswer(v);
            v.Reply = HelloReply.AlreadyBound;
            // After the spawn wrote its secret there: the quarantine cannot be written.
            File.SetUnixFileMode(folders.Host, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        };
        var spawned = fake.Spawned.Count;
        try
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);
            File.Exists(folders.CompromisedFile).ShouldBeFalse("control: the quarantine was written");
            rig.Log.Lines.ShouldContain(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Error && l.Text.Contains("until the sandbox restarts", StringComparison.Ordinal));

            Idle(fake);
            (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);
            fake.Spawned.Count.ShouldBe(spawned + 1, "a quarantine that could not be written let the key boot again");
            (await rig.Runner.StatusAsync(Ct)).Warnings.ShouldContain(MicroVmBackend.QuarantinedWarning(key, folders.CompromisedFile));
        }
        finally
        {
            File.SetUnixFileMode(folders.Host, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>A quarantine is the workspace's: deleting the workspace removes it, and the key's folder goes whole.</summary>
    private static async Task DeleteQuarantined()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock);
        var key = VmRig.NewKey(MachineKind.Person);
        await AsleepAsync(rig, clock, key);
        fake.Configure = v =>
        {
            IdleAnswer(v);
            v.Reply = HelloReply.AlreadyBound;
        };
        await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct));
        File.Exists(rig.Folders(key).CompromisedFile).ShouldBeTrue("control: the machine was not quarantined");

        await rig.Runner.DeleteWorkspaceAsync(key, Ct).WaitAsync(Bound, Ct);

        Directory.Exists(rig.Folders(key).Root).ShouldBeFalse("a quarantined workspace's folder was left after its delete");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>The host's socket (made just before the VMM) fails: the create throws, and the layer it made is gone with it.</summary>
    private static async Task SocketFailureLeavesNoLayer()
    {
        var fake = new FakeLauncher();
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());
        var key = VmRig.NewKey(MachineKind.Person);
        var want = new MachineWant(key, MachineKind.Person, Containers: false, Kept: true);

        await Should.ThrowAsync<IOException>(() => rig.Backend.CreateAsync(want, rig.Backend.Begin(false), () => throw new IOException("no socket"), Ct));

        fake.Spawned.ShouldBeEmpty();
        File.Exists(rig.Folders(key).LayerImage).ShouldBeFalse("a create whose socket could not be made left its layer");
        File.Exists(rig.Folders(key).WorkspaceImage).ShouldBeTrue("control: the workspace was made");
    }

    /// <summary>
    /// The service's end runs while a boot is spawning its VMM (it starts from inside the stand-in's spawn, on another thread): the
    /// VMM that boot spawns is ended with the rest, and nothing is spawned once the end has run.
    /// </summary>
    private static async Task EndDuringBoot()
    {
        var fake = new FakeLauncher();
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());
        Task? ending = null;
        fake.Configure = v =>
        {
            if (ending is not null) return;
            ending = Task.Run(() => rig.Backend.DisposeAsync().AsTask());
            // Long enough for the end to take its snapshot, were it not held until the spawn is entered.
            Thread.Sleep(Quiet);
        };
        var run = rig.RunAsync(VmRig.NewKey(MachineKind.Person), "true");
        // Whatever the command makes of its machine's end (that is the host's), it ends.
        (await Task.WhenAny(run, Task.Delay(Bound, Ct))).ShouldBe(run, "the command under the service's end did not end");
        await ending!.WaitAsync(Bound, Ct);

        fake.Spawned.ShouldHaveSingleItem();
        fake.Spawned[0].Killed.ShouldBeTrue("the service's end left a VMM running that a boot spawned as it ended");

        var want = new MachineWant(VmRig.NewKey(MachineKind.Person), MachineKind.Person, Containers: false, Kept: true);
        (await Should.ThrowAsync<InvalidOperationException>(() => rig.Backend.CreateAsync(want, rig.Backend.Begin(false), () => Task.CompletedTask, Ct)))
            .Message.ShouldBe(MicroVmBackend.Stopping);
        fake.Spawned.ShouldHaveSingleItem("a VMM was spawned after the service's end");
    }

    /// <summary>A listener of the test's own, outside any machine folder, that counts what connects to it.</summary>
    private static DecoyListener Decoy(string path) => new(path);

    private sealed class DecoyListener : IDisposable
    {
        private readonly System.Net.Sockets.Socket _socket = new(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        private int _accepted;

        public DecoyListener(string path)
        {
            Path = path;
            _socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
            _socket.Listen(8);
            _ = AcceptAsync();
        }

        public string Path { get; }
        public int Accepted => Volatile.Read(ref _accepted);

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    using var peer = await _socket.AcceptAsync();
                    Interlocked.Increment(ref _accepted);
                }
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException) { }
        }

        public void Dispose() => _socket.Dispose();
    }

    // ------------------------------------------------------------------------------------------------- helpers

    private static RunSpec Spec(string key) => new(key, ["echo", "hi"], null, Timeout, 1000, null);

    /// <summary>Stand-ins whose guest-busy says nothing runs, so an idle pass puts their machines to sleep.</summary>
    private static FakeLauncher Idle(FakeLauncher fake)
    {
        fake.Configure = IdleAnswer;
        return fake;
    }

    private static void IdleAnswer(FakeVmm v) => v.Answer = async e =>
    {
        if (e.IsGuestBusy)
        {
            await e.StdoutAsync("0\n");
            await e.ExitAsync(0);
            return;
        }
        await FakeVmm.DefaultAnswer(e);
    };

    private static async Task<int> IdlePassAsync(VmRig rig, SteppedClock clock)
    {
        clock.Advance(TimeSpan.FromSeconds(rig.Settings.IdleSeconds + 1));
        return await rig.Machines.ReapIdleAsync(Ct).WaitAsync(Bound, Ct);
    }

    /// <summary>The key's kept machine made, then put to sleep by an idle pass.</summary>
    private static async Task AsleepAsync(VmRig rig, SteppedClock clock, string key)
    {
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        (await IdlePassAsync(rig, clock)).ShouldBe(1, "control: the machine did not go to sleep");
        (await rig.Backend.LookAsync(key, Ct))!.State.ShouldBe(MachineState.Stopped);
    }

    /// <summary>Moves the clock a second at a time until <paramref name="task"/> ends; false when it has not after <paramref name="most"/>.</summary>
    private static async Task<bool> StepUntilAsync(SteppedClock clock, Task task, TimeSpan most)
    {
        for (var moved = TimeSpan.Zero; moved <= most; moved += TimeSpan.FromSeconds(1))
        {
            if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromMilliseconds(200), Ct)) == task) return true;
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        return await Task.WhenAny(task, Task.Delay(Quiet, Ct)) == task;
    }

    private static FakeVmm Spawned(FakeLauncher fake, int index)
    {
        var clock = Stopwatch.StartNew();
        while (fake.Spawned.Count <= index)
        {
            if (clock.Elapsed > Bound) throw new TimeoutException($"No VMM number {index} was spawned.");
            Thread.Sleep(10);
        }
        return fake.Spawned[index];
    }

    /// <summary>The file's identity: its inode and its birth time (a new file may get a freed inode's number again).</summary>
    private static async Task<string> InodeAsync(string path) =>
        (await Run.Async("/usr/bin/stat", ["-c", "%i %w", path], TimeSpan.FromSeconds(10))).Stdout.Trim();

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
