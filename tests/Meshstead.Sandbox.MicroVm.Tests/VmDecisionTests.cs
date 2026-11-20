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

    /// <summary>Who ends a command's group: root (from the lower) only in a person's own machine; the agent in a room's and a scratch one.</summary>
    private static readonly (MachineKind Kind, string User)[] Killers = [(MachineKind.Person, "root"), (MachineKind.Room, "agent"), (MachineKind.Scratch, "agent")];

    [Theory]
    [InlineData("phase one runs under the budget")]
    [InlineData("phase two runs under the deadline")]
    [InlineData("a refused exec in a kept machine heals it once; otherwise the refusal is the error it was")]
    [InlineData("an abandoned command's group is killed at once, by the key's killer")]
    [InlineData("past its timeout the group is killed after the grace; a killer that fails ends the machine")]
    [InlineData("an exit 137 with more memory kills is out of memory, read from the guest's work cgroup")]
    [InlineData("a service exec gets no stdin, a command gets its stdin")]
    [InlineData("the agent gets the profile's variables in the workspace; root runs from the lower, in /, with none")]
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
            command.Request.Env.ShouldBe(MachineProfile.Variables(kind, VmRig.FakePath).ToList(), $"a {kind} command's environment is not the profile's with the root image's PATH");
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
    [InlineData("the status says the backend is a preview; a checkpoint fails and its command still runs")]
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
            case "the status says the backend is a preview; a checkpoint fails and its command still runs": await Preview(); break;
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

    private static async Task TakenOver()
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
        var spawned = fake.Spawned.Count;

        (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);

        fake.Spawned.Count.ShouldBe(spawned + 1, "a taken-over machine was booted again by itself");
        fake.Spawned[^1].Exited.IsCompleted.ShouldBeTrue("the taken-over machine's VMM was left running");
        var folders = rig.Folders(key);
        File.Exists(folders.LayerImage).ShouldBeFalse("the taken-over machine's layer was kept");
        File.Exists(folders.RecordFile).ShouldBeFalse();
        File.Exists(folders.WorkspaceImage).ShouldBeTrue("the taken-over machine's workspace was deleted");
        rig.Log.Lines.Count(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Error && l.Text.Contains("taken over", StringComparison.Ordinal))
            .ShouldBe(1, "a takeover was not one loud line");

        // Its next command gets the sentence and boots nothing.
        Idle(fake);
        (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.TakenOver);
        fake.Spawned.Count.ShouldBe(spawned + 1, "a taken-over machine was booted again by itself");
        rig.Audit().ShouldBeEmpty();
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
        await using var rig = await VmRig.FakeAsync(fake, new SteppedClock());
        var key = VmRig.NewKey(MachineKind.Person);

        var result = await rig.Runner.RunAsync(Spec(key) with { Checkpoint = CheckpointId.ForTurn(Guid.NewGuid()) }, Ct).WaitAsync(Bound, Ct);

        result.End.ShouldBe(RunEnd.Exited, "a command whose checkpoint could not be made did not run");
        result.Checkpoint.ShouldBe(CheckpointState.Failed, "a microVM's checkpoint was said to be made (it has no undo points yet)");
        (await rig.Backend.Workspaces.HasAsync(key, CheckpointId.ForTurn(Guid.NewGuid()), Timeout, Ct)).ShouldBeFalse();
        Directory.Exists(rig.Folders(key).Checkpoints).ShouldBeFalse("an undo point's folder was made");
        var status = await rig.Runner.StatusAsync(Ct);
        status.Warnings.ShouldContain(MicroVmBackend.PreviewWarning);
        MicroVmBackend.PreviewWarning.ShouldBe("microVM preview: no network and no undo yet.");
        status.ImagePresent.ShouldBeTrue("control: the root image is there");
        rig.Audit().ShouldBeEmpty();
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
