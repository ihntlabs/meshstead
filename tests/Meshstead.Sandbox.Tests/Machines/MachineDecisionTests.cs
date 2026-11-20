using System.Runtime.Versioning;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests.Machines;

/// <summary>
/// The host's machine decisions (<see cref="WorkspaceMachines"/>), on a backend that records every call (<see cref="RecordingBackend"/>)
/// and holds the host to the seam's contract. No engine: each row is the host's own guard, seen in the calls it makes or does not make.
/// The key's network socket is real (<see cref="EgressSockets"/> in a folder of its own), so a row sees whether the host closed it.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class MachineDecisionTests
{
    private static readonly string Key = WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-00000000d001"), "helper");

    [Theory]
    [InlineData("differing and busy: no call, and the error")]
    [InlineData("differing, busy and stopped: replaced")]
    [InlineData("differing, running and idle: replaced")]
    [InlineData("kept, stopped and matching: started")]
    [InlineData("a failed start: one remove and one create, and a second failure is the error")]
    [InlineData("memory reserved before the create, released on its throw")]
    [InlineData("a create that throws with its machine running keeps its memory held")]
    [InlineData("a removal that is not confirmed holds a running machine's memory and makes nothing beside it")]
    [InlineData("a machine found not running under a command is started again when its backend keeps layers, else replaced")]
    [InlineData("the idle pass skips a held key")]
    [InlineData("a stop that is not confirmed keeps the socket")]
    [InlineData("the socket is made before the machine, on create and on wake")]
    [InlineData("a key the backend refuses is given no socket at its wake")]
    [InlineData("a start that quarantines the machine closes its socket")]
    [InlineData("a create that quarantines the machine closes its socket and releases its memory")]
    [InlineData("a quarantined machine that still runs keeps its socket until it is gone")]
    [InlineData("the idle pass closes the socket of a key quarantined under a command, whose machine is no longer listed")]
    public async Task the_host_decides(string row)
    {
        await using var rig = await Rig.StartAsync();
        switch (row)
        {
            case "differing and busy: no call, and the error": await DifferingAndBusy(rig); break;
            case "differing, busy and stopped: replaced": await DifferingBusyStopped(rig); break;
            case "differing, running and idle: replaced": await DifferingRunningIdle(rig); break;
            case "kept, stopped and matching: started": await KeptStoppedMatching(rig); break;
            case "a failed start: one remove and one create, and a second failure is the error": await FailedStart(rig); break;
            case "memory reserved before the create, released on its throw": await ReservedBeforeCreate(rig); break;
            case "a create that throws with its machine running keeps its memory held": await CreateThrowsRunning(rig); break;
            case "a removal that is not confirmed holds a running machine's memory and makes nothing beside it": await RemovalNotConfirmed(rig); break;
            case "a machine found not running under a command is started again when its backend keeps layers, else replaced": await HealedMachine(rig); break;
            case "the idle pass skips a held key": await IdleSkipsHeld(rig); break;
            case "a stop that is not confirmed keeps the socket": await UnconfirmedStop(rig); break;
            case "the socket is made before the machine, on create and on wake": await SocketBeforeMachine(rig); break;
            case "a key the backend refuses is given no socket at its wake": await RefusedKeyGetsNoSocket(rig); break;
            case "a start that quarantines the machine closes its socket": await QuarantiningStartClosesSocket(rig); break;
            case "a create that quarantines the machine closes its socket and releases its memory": await QuarantiningCreateClosesSocket(rig); break;
            case "a quarantined machine that still runs keeps its socket until it is gone": await RunningQuarantineKeepsSocket(rig); break;
            case "the idle pass closes the socket of a key quarantined under a command, whose machine is no longer listed": await IdlePassClosesRefusedSocket(rig); break;
            default: throw new ArgumentOutOfRangeException(nameof(row), row, "no such row");
        }
    }

    private static async Task DifferingAndBusy(Rig rig)
    {
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = rig.Machines.UseAsync(Key, async _ =>
        {
            running.SetResult();
            await release.Task;
            return 0;
        }, Ct);
        await running.Task;

        rig.Backend.Difference = "image";
        rig.Backend.Clear();
        var refused = await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));

        refused.Message.ShouldBe("The workspace's container differs from the seal; it is replaced once its commands have ended.");
        rig.Backend.Calls.ShouldBe(["look", "difference m1"], "a machine that differs was touched while a command runs in it");
        rig.Backend.StateOf(Key).ShouldBe(MachineState.Running);
        release.SetResult();
        await inFlight;
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task DifferingBusyStopped(Rig rig)
    {
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = rig.Machines.UseAsync(Key, async _ =>
        {
            running.SetResult();
            await release.Task;
            return 0;
        }, Ct);
        await running.Task;
        // The machine stopped under its command: nothing runs in it to end, so it is replaced, commands in flight or not.
        rig.Backend.StopBehindTheHost(Key);

        rig.Backend.Difference = "image";
        rig.Backend.Clear();
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m2", "a stopped machine that differs was not replaced while a command was counted in it");

        rig.Backend.Calls.ShouldBe(["look", "difference m1", "remove m1", "create reserved=True socket=yes"]);
        release.SetResult();
        await inFlight;
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task DifferingRunningIdle(Rig rig)
    {
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");

        rig.Backend.Difference = "image";
        rig.Backend.Clear();
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m2", "a running machine that differs, with nothing in flight, was not replaced");

        rig.Backend.Calls.ShouldBe(["look", "difference m1", "remove m1", "create reserved=True socket=yes"]);
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task KeptStoppedMatching(Rig rig)
    {
        await rig.AsleepAsync();

        rig.Backend.Clear();
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1", "the kept machine was not the one woken");

        rig.Backend.Calls.ShouldBe(["look", "difference m1", "start m1 socket=yes"]);
        rig.Backend.StateOf(Key).ShouldBe(MachineState.Running);
        rig.Machines.Admission.Keys().ShouldBe([Key]);
        rig.Egress.IsListening(Key).ShouldBeTrue("the woken machine has no socket of this start");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task FailedStart(Rig rig)
    {
        await rig.AsleepAsync();
        rig.Backend.StartFails = true;

        rig.Backend.Clear();
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m2", "the machine that could not start was not replaced");
        rig.Backend.Calls.ShouldBe(["look", "difference m1", "start m1 socket=yes", "remove m1", "create reserved=True socket=yes"]);
        rig.Backend.Audit().ShouldBeEmpty();

        // The replacement fails too: its error is the command's, after one remove and one create.
        await rig.AsleepAsync();
        rig.Backend.CreateFails = new InvalidOperationException("the second failure");
        rig.Backend.Clear();
        (await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct))).Message.ShouldBe("the second failure");
        rig.Backend.Calls.ShouldBe(["look", "difference m2", "start m2 socket=yes", "remove m2", "create reserved=True socket=yes"]);
        rig.Machines.Admission.Keys().ShouldBeEmpty("the failed replacement kept its memory");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task ReservedBeforeCreate(Rig rig)
    {
        rig.Backend.CreateFails = new InvalidOperationException("the engine refused");

        (await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct))).Message.ShouldBe("the engine refused");

        rig.Backend.Calls.ShouldBe(["look", "create reserved=True socket=yes"], "the machine was made before its memory was reserved");
        rig.Machines.Admission.Keys().ShouldBeEmpty("a create that threw kept its memory");
        rig.Machines.Admission.ReservedBytes.ShouldBe(0);
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task CreateThrowsRunning(Rig rig)
    {
        rig.Backend.CreateFails = new InvalidOperationException("the backend broke after it started the machine");
        rig.Backend.CreateLeavesRunning = true;

        await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));

        // The backend broke its contract (a throw with its machine running): the host looks again and keeps what the machine holds.
        rig.Backend.StateOf(Key).ShouldBe(MachineState.Running, "control: the machine runs on");
        rig.Machines.Admission.Keys().ShouldBe([Key], "the host released the memory of a machine that runs on");
        rig.Machines.Admission.ReservedBytes.ShouldBe(rig.Backend.ReserveBytes);
        rig.Backend.Audit().ShouldBeEmpty();

        // A make that failed with its machine not running releases: nothing runs behind the memory.
        rig.Backend.Clear();
        rig.Backend.CreateFails = new InvalidOperationException("again");
        rig.Backend.CreateLeavesRunning = false;
        rig.Backend.StopBehindTheHost(Key);
        rig.Machines.Admission.Release(Key);
        rig.Backend.Difference = "image";
        await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));
        rig.Machines.Admission.Keys().ShouldBeEmpty("a create that failed with its machine stopped kept its memory");

        // A backend that cannot say is no reason to release: the memory stays held, and the idle pass lets go of what nothing runs behind.
        rig.Backend.Clear();
        rig.Backend.CannotSayIfRunning = true;
        await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));
        rig.Backend.CannotSayIfRunning = false;
        rig.Machines.Admission.Keys().ShouldBe([Key], "a make whose machine could not be said not to run released its memory");
        await rig.IdlePassAsync();
        rig.Machines.Admission.Keys().ShouldBeEmpty("the idle pass kept the memory of a machine that does not run");
    }

    private static async Task RemovalNotConfirmed(Rig rig)
    {
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        // The memory is held by nothing (the machine's make threw while it ran on, and an older host released it).
        rig.Machines.Admission.Release(Key);
        rig.Backend.Difference = "image";
        rig.Backend.RemoveConfirms = false;
        rig.Backend.Clear();

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));

        refused.Message.ShouldBe(WorkspaceMachines.PreemptFailed);
        rig.Backend.Calls.ShouldNotContain(c => c.StartsWith("create", StringComparison.Ordinal), "a machine was made beside one that could not be removed");
        rig.Backend.StateOf(Key).ShouldBe(MachineState.Running, "control: the machine runs on");
        rig.Machines.Admission.Keys().ShouldBe([Key], "a running machine that could not be removed holds no memory");
        rig.Backend.Audit().ShouldBeEmpty();

        // A machine that is not running holds none.
        rig.Backend.StopBehindTheHost(Key);
        rig.Machines.Admission.Release(Key);
        await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));
        rig.Machines.Admission.Keys().ShouldBeEmpty("a stopped machine that could not be removed was held");
    }

    private static async Task HealedMachine(Rig rig)
    {
        // A backend that replaces: the machine is removed and a new one made.
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        rig.Backend.StopBehindTheHost(Key);
        rig.Backend.Clear();
        (await rig.Machines.HealAsync(Key, "m1", Ct)).ShouldBe("m2");
        rig.Backend.Calls.ShouldContain("remove m1");
        rig.Backend.Calls.ShouldNotContain(c => c.StartsWith("start", StringComparison.Ordinal));

        // A backend whose machines keep a good layer once they booted: the same machine is started again.
        rig.Backend.WakesAHealedMachine = true;
        rig.Backend.StopBehindTheHost(Key);
        rig.Backend.Clear();
        (await rig.Machines.HealAsync(Key, "m2", Ct)).ShouldBe("m2");
        rig.Backend.Calls.ShouldContain(c => c.StartsWith("start m2", StringComparison.Ordinal), "a healed machine was not started again");
        rig.Backend.Calls.ShouldNotContain(c => c.StartsWith("remove", StringComparison.Ordinal), "a healed machine lost its layer");
        rig.Backend.Calls.ShouldNotContain(c => c.StartsWith("create", StringComparison.Ordinal));
        rig.Machines.Admission.Keys().ShouldBe([Key]);

        // One that differs from what is wanted is replaced, as ever.
        rig.Backend.StopBehindTheHost(Key);
        rig.Backend.Difference = "image";
        rig.Backend.Clear();
        (await rig.Machines.HealAsync(Key, "m2", Ct)).ShouldBe("m3");
        rig.Backend.Calls.ShouldContain("remove m2");

        // And one that cannot start is replaced once (the backend's own rule), the host's own replacement.
        rig.Backend.Difference = null;
        rig.Backend.StopBehindTheHost(Key);
        rig.Backend.StartFails = true;
        rig.Backend.Clear();
        (await rig.Machines.HealAsync(Key, "m3", Ct)).ShouldBe("m4");
        rig.Backend.Calls.ShouldContain("remove m3");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task IdleSkipsHeld(Rig rig)
    {
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");

        // A command in flight.
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = rig.Machines.UseAsync(Key, async _ =>
        {
            running.SetResult();
            await release.Task;
            return 0;
        }, Ct);
        await running.Task;
        (await rig.IdlePassAsync()).ShouldBe(0, "a machine with a command in flight went to sleep");
        rig.Backend.Calls.ShouldNotContain("stop m1");
        release.SetResult();
        await inFlight;

        // An exclusive (a checkpoint) holding new commands out.
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exclusive = rig.Machines.ExclusiveAsync(Key, TimeSpan.FromSeconds(30), async _ =>
        {
            holding.SetResult();
            await letGo.Task;
            return 0;
        }, Ct);
        await holding.Task;
        (await rig.IdlePassAsync()).ShouldBe(0, "a machine an exclusive holds went to sleep");
        rig.Backend.Calls.ShouldNotContain("stop m1");
        letGo.SetResult();
        await exclusive;

        // A command getting ready, holding the key's lock.
        rig.Backend.LookGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entering = rig.Machines.EnsureAsync(Key, Ct);
        await rig.Backend.LookEntered.Task;
        (await rig.IdlePassAsync()).ShouldBe(0, "a machine whose lock is held went to sleep");
        rig.Backend.Calls.ShouldNotContain("stop m1");
        rig.Backend.LookGate.SetResult();
        rig.Backend.LookGate = null;
        (await entering).ShouldBe("m1");

        // Control: with nothing holding it, the same machine goes to sleep.
        (await rig.IdlePassAsync()).ShouldBe(1, "control: the idle machine did not go to sleep");
        rig.Backend.Calls.ShouldContain("stop m1");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task UnconfirmedStop(Rig rig)
    {
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        rig.Backend.StopConfirms = false;

        var slept = await rig.IdlePassAsync();

        rig.Backend.Calls.ShouldContain("stop m1");
        rig.Egress.IsListening(Key).ShouldBeTrue("a machine that may still run lost its socket");
        rig.Machines.Admission.Keys().ShouldBe([Key], "a machine that may still run lost its memory");
        rig.Backend.Calls.ShouldNotContain("disk", "a machine whose stop was not confirmed was measured as asleep");
        slept.ShouldBe(0);
        rig.Backend.Audit().ShouldBeEmpty();

        // Control: a confirmed stop closes it.
        rig.Backend.StopConfirms = true;
        (await rig.IdlePassAsync()).ShouldBe(1);
        rig.Egress.IsListening(Key).ShouldBeFalse("control: the sleeping machine kept its socket");
        rig.Machines.Admission.Keys().ShouldBeEmpty();
    }

    private static async Task SocketBeforeMachine(Rig rig)
    {
        rig.Egress.IsListening(Key).ShouldBeFalse("control: the key has no socket before its first command");
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        rig.Backend.Calls.ShouldBe(["look", "create reserved=True socket=yes"], "the machine was made before its socket");

        (await rig.IdlePassAsync()).ShouldBe(1);
        rig.Egress.IsListening(Key).ShouldBeFalse("control: the sleeping machine's socket is closed");
        rig.Backend.Clear();
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        rig.Backend.Calls.ShouldBe(["look", "difference m1", "start m1 socket=yes"], "the machine was woken before its socket was made again");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// A key whose machine is quarantined is wakened with no socket made for it: the backend's start sees none and throws at once, and
    /// nothing is left listening. The memory is as for any failed start (held until the idle pass finds no machine running).
    /// </summary>
    private static async Task RefusedKeyGetsNoSocket(Rig rig)
    {
        await rig.AsleepAsync();
        rig.Egress.IsListening(Key).ShouldBeFalse("control: the sleeping machine has no socket");
        rig.Backend.Refusing = true;

        rig.Backend.Clear();
        (await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct))).Message.ShouldBe("The machine was taken over.");

        rig.Backend.Calls.ShouldBe(["look", "difference m1", "start m1 socket=no"], "a socket was made for a key the backend refuses");
        rig.Egress.IsListening(Key).ShouldBeFalse("a refused key was left a socket");
        rig.Backend.Audit().ShouldBeEmpty();
        rig.Machines.Admission.Keys().ShouldBe([Key], "control: a failed start leaves its memory for the idle pass, as ever");
        (await rig.IdlePassAsync()).ShouldBe(0);
        rig.Machines.Admission.Keys().ShouldBeEmpty("the idle pass kept the memory of a key whose machine does not run");
    }

    /// <summary>
    /// A wake whose start quarantines the machine (its VMM ended): the socket the wake made is closed again, and the key's memory is
    /// left as a failed start leaves it, for the idle pass to release.
    /// </summary>
    private static async Task QuarantiningStartClosesSocket(Rig rig)
    {
        await rig.AsleepAsync();
        rig.Backend.Quarantines = true;

        rig.Backend.Clear();
        await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));

        rig.Backend.Calls.ShouldBe(["look", "difference m1", "start m1 socket=yes"], "control: the wake made its socket before the start");
        rig.Egress.IsListening(Key).ShouldBeFalse("a quarantined machine's socket was left listening");
        rig.Backend.Audit().ShouldBeEmpty();
        rig.Machines.Admission.Keys().ShouldBe([Key], "control: a failed start leaves its memory for the idle pass, as ever");
        (await rig.IdlePassAsync()).ShouldBe(0);
        rig.Machines.Admission.Keys().ShouldBeEmpty("the idle pass kept the memory of a key whose machine does not run");
    }

    /// <summary>A make that quarantines the machine after the host made its socket: the socket is closed with the memory's release.</summary>
    private static async Task QuarantiningCreateClosesSocket(Rig rig)
    {
        rig.Backend.Quarantines = true;

        await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));

        rig.Backend.Calls.ShouldBe(["look", "create reserved=True socket=yes"], "control: the make saw its socket");
        rig.Egress.IsListening(Key).ShouldBeFalse("a quarantined machine's socket was left listening");
        rig.Machines.Admission.Keys().ShouldBeEmpty("a make that quarantined the machine kept its memory");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// A quarantined machine whose VMM is not reaped (it still runs) keeps its socket, and its memory, as a stop that is not confirmed
    /// does: closing it would leave a running machine bound to a deleted folder. The idle pass closes it once the machine is gone.
    /// </summary>
    private static async Task RunningQuarantineKeepsSocket(Rig rig)
    {
        rig.Backend.Quarantines = true;
        rig.Backend.CreateLeavesRunning = true;

        await Should.ThrowAsync<InvalidOperationException>(() => rig.Machines.EnsureAsync(Key, Ct));

        rig.Backend.StateOf(Key).ShouldBe(MachineState.Running, "control: the quarantined machine runs on");
        rig.Egress.IsListening(Key).ShouldBeTrue("the socket of a machine that still runs was closed by the make");
        rig.Machines.Admission.Keys().ShouldBe([Key], "a machine that runs on lost its memory");
        rig.Backend.Audit().ShouldBeEmpty();

        // An idle pass while it runs closes nothing.
        rig.Backend.StopConfirms = false;
        (await rig.IdlePassAsync()).ShouldBe(0);
        rig.Egress.IsListening(Key).ShouldBeTrue("the idle pass closed the socket of a machine that still runs");
        rig.Backend.Audit().ShouldBeEmpty();

        // Reaped at last: the next pass closes the socket, and lets go of the memory.
        rig.Backend.StopBehindTheHost(Key);
        (await rig.IdlePassAsync()).ShouldBe(0);
        rig.Egress.IsListening(Key).ShouldBeFalse("the socket of a quarantined machine that is gone was left listening");
        rig.Machines.Admission.Keys().ShouldBeEmpty();
        rig.Backend.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// A machine quarantined under a command (its VMM ended, its record and layer discarded) is not listed by the backend any more, so
    /// nothing the pass does for machines reaches its socket: the pass looks at the sockets it has made for refused keys.
    /// </summary>
    private static async Task IdlePassClosesRefusedSocket(Rig rig)
    {
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        rig.Egress.IsListening(Key).ShouldBeTrue("control: the running machine has its socket");
        rig.Backend.Refusing = true;
        await rig.Backend.RemoveAsync("m1", Key);

        (await rig.IdlePassAsync()).ShouldBe(0);

        rig.Backend.Calls.ShouldNotContain(c => c.StartsWith("stop", StringComparison.Ordinal), "control: the machine was not listed");
        rig.Egress.IsListening(Key).ShouldBeFalse("the socket of a quarantined key was left listening");
        rig.Machines.Admission.Keys().ShouldBeEmpty();
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(SandboxSettings settings, EgressSockets egress)
        {
            Settings = settings;
            Egress = egress;
            Machines = new WorkspaceMachines(Backend, settings, egress, new NoRunnerDelays(), Time, NullLogger.Instance);
            Backend.Reserved = Machines.Admission.Keys;
            Backend.Listening = egress.IsListening;
        }

        public SandboxSettings Settings { get; }
        public ManualTimeProvider Time { get; } = new();
        public RecordingBackend Backend { get; } = new();
        public EgressSockets Egress { get; }
        public WorkspaceMachines Machines { get; }

        public static async Task<Rig> StartAsync()
        {
            var settings = new SandboxSettings
            {
                Token = new string('t', SandboxSettings.MinTokenLength),
                Endpoint = "unix:///nowhere/podman.sock",
                EgressDirectory = SandboxEgressArgs.NewFolder(),
                EgressToken = SandboxEgressArgs.Token,
                EgressCore = "127.0.0.1:9",
            };
            var egress = new EgressSockets(Options.Create(settings), new ContainerEgressPlacement(settings), TimeProvider.System, NullLogger<EgressSockets>.Instance);
            await egress.StartAsync(CancellationToken.None);
            return new Rig(settings, egress);
        }

        /// <summary>An idle pass once the key's last use is past the idle time; the calls before it are cleared.</summary>
        public Task<int> IdlePassAsync()
        {
            Time.Advance(TimeSpan.FromSeconds(Settings.IdleSeconds + 1));
            Backend.Clear();
            return Machines.ReapIdleAsync(Ct);
        }

        /// <summary>The key's kept machine made, then put to sleep by an idle pass.</summary>
        public async Task AsleepAsync()
        {
            await Machines.EnsureAsync(Key, Ct);
            (await IdlePassAsync()).ShouldBe(1, "control: the machine did not go to sleep");
            Backend.StateOf(Key).ShouldBe(MachineState.Stopped);
        }

        public async ValueTask DisposeAsync() => await Egress.DisposeAsync();
    }
}
