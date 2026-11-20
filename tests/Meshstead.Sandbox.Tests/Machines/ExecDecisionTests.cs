using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests.Machines;

/// <summary>
/// The host's exec flow (<see cref="SandboxRunner"/>), on a backend that records every call (<see cref="RecordingBackend"/>) and runs
/// each exec as the row scripts it. No engine and no wall clock: the request's budget, its deadline and the abandon grace fire only
/// when a row moves the <see cref="SteppedClock"/>. Each row is the host's own rule, seen in the calls it makes (the exec's machine, user,
/// kind and argv) and in how the run ends.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ExecDecisionTests
{
    private static readonly string Key = WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-00000000e001"), "helper");
    private static readonly string ScratchKey = WorkspaceKey.ForScratch(Guid.Parse("0a000000-0000-0000-0000-00000000e002"));
    private static readonly string RoomKey = WorkspaceKey.ForRoom(Guid.Parse("0a000000-0000-0000-0000-00000000e003"));

    /// <summary>
    /// Who ends a command's group, by the key's kind: root only in a person's own machine (what the agent started through sudo is
    /// root's); in a room's and a scratch machine the agent, never root.
    /// </summary>
    private static readonly (string Key, string User)[] Killers = [(Key, "root"), (RoomKey, "agent"), (ScratchKey, "agent")];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Real time, far past anything a row waits for: a hang fails the row instead of stalling the suite.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>Real time a row gives something that must not happen, to show it did not.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    [Theory]
    [InlineData("phase one runs under the budget")]
    [InlineData("phase two runs under the deadline; no answer stops a machine the command is alone in")]
    [InlineData("a refused exec in a kept machine heals it once; otherwise the refusal is the error it was")]
    [InlineData("an abandoned command's group is killed at once, by the key's killer")]
    [InlineData("past its timeout the group is killed after the grace; a killer that fails stops the machine")]
    [InlineData("an exit 137 with more memory kills is out of memory, read from the backend's own memory events")]
    [InlineData("a memory events path that is not a plain absolute path refuses the start")]
    public async Task the_host_runs_it(string row)
    {
        await using var rig = await Rig.StartAsync();
        switch (row)
        {
            case "phase one runs under the budget": await PhaseOneUnderTheBudget(rig); break;
            case "phase two runs under the deadline; no answer stops a machine the command is alone in": await PhaseTwoUnderTheDeadline(rig); break;
            case "a refused exec in a kept machine heals it once; otherwise the refusal is the error it was": await RefusedHeals(rig); break;
            case "an abandoned command's group is killed at once, by the key's killer": await AbandonedKilled(rig); break;
            case "past its timeout the group is killed after the grace; a killer that fails stops the machine": await TimedOutKilled(rig); break;
            case "an exit 137 with more memory kills is out of memory, read from the backend's own memory events": await OutOfMemory(rig); break;
            case "a memory events path that is not a plain absolute path refuses the start": RefusesUnplainPath(rig); break;
            default: throw new ArgumentOutOfRangeException(nameof(row), row, "no such row");
        }
    }

    private static async Task PhaseOneUnderTheBudget(Rig rig)
    {
        var entered = Signal();
        rig.Backend.Exec = async call =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, call.Budget);
            throw new UnreachableException();
        };
        var run = rig.Runner.RunAsync(Spec(Key), Ct);
        await entered.Task.WaitAsync(Bound, Ct);

        rig.Clock.Advance(Timeout);

        (await Task.WhenAny(run, Task.Delay(Bound, Ct))).ShouldBe(run, "phase one outlived the request's budget");
        (await run).End.ShouldBe(RunEnd.NotStarted, "a command that was never started was said to have run");
        rig.Backend.Calls.Count(c => c.StartsWith("prepare m1 agent command /bin/sh -c ", StringComparison.Ordinal)).ShouldBe(1);
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task PhaseTwoUnderTheDeadline(Rig rig)
    {
        var started = Signal();
        rig.Backend.Exec = _ => Task.FromResult<IPendingExec>(new Pending(async deadline =>
        {
            started.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, deadline);
            throw new UnreachableException();
        }));
        var run = rig.Runner.RunAsync(Spec(Key), Ct);
        await started.Task.WaitAsync(Bound, Ct);

        rig.Clock.Advance(Timeout);
        (await Task.WhenAny(run, Task.Delay(Quiet, Ct))).ShouldNotBe(run, "phase two ended at the budget: it has until the backstop");
        rig.Backend.Calls.ShouldNotContain("stop m1");

        rig.Clock.Advance(SandboxRunner.Backstop);
        (await run.WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Unanswered);
        rig.Backend.Calls.ShouldContain("stop m1", "a command that may have started, alone in its machine, was left running");
        rig.Machines.Admission.Keys().ShouldBeEmpty("the stopped machine kept its memory");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task RefusedHeals(Rig rig)
    {
        (await rig.Machines.EnsureAsync(Key, Ct)).ShouldBe("m1");
        rig.Backend.Clear();
        rig.Backend.Exec = call =>
        {
            if (call.Id != "m1") return Task.FromResult<IPendingExec>(new Pending(_ => Task.FromResult<IExecSession>(new Script().Says("4242 0\nhealed\n").Ends(0))));
            // The machine stopped under the command: the backend refuses the exec.
            rig.Backend.StopBehindTheHost(Key);
            throw new MachineExecRefusedException("refused", new IOException("the machine is not running"));
        };

        var result = await rig.Runner.RunAsync(Spec(Key), Ct).WaitAsync(Bound, Ct);

        result.End.ShouldBe(RunEnd.Exited);
        result.Stdout.ShouldBe("healed\n");
        rig.Backend.Calls.Select(Short).ShouldBe(["look", "difference m1", "pids m1", "prepare m1 agent command", "look", "remove m1",
            "create reserved=True socket=yes", "prepare m2 agent command"], "the kept machine was not replaced once, with the command run in the new one");
        rig.Backend.Audit().ShouldBeEmpty();

        // A second refusal, in the new machine, is the error it was: the backend's own.
        rig.Backend.Clear();
        rig.Backend.Exec = _ =>
        {
            rig.Backend.StopBehindTheHost(Key);
            throw new MachineExecRefusedException("refused", new IOException("the machine is not running"));
        };
        await Should.ThrowAsync<IOException>(() => rig.Runner.RunAsync(Spec(Key), Ct).WaitAsync(Bound, Ct));
        rig.Backend.Calls.Count(c => c.StartsWith("remove", StringComparison.Ordinal)).ShouldBeLessThanOrEqualTo(1, "a refused machine was healed more than once for one command");

        // A key that is not kept is not healed: the refusal is the error it was, never the seam's wrapper.
        rig.Backend.Clear();
        rig.Backend.Exec = _ => throw new MachineExecRefusedException("refused", new IOException("the machine is not running"));
        await Should.ThrowAsync<IOException>(() => rig.Runner.RunAsync(Spec(ScratchKey), Ct).WaitAsync(Bound, Ct));
        rig.Backend.Calls.ShouldNotContain(c => c.StartsWith("remove", StringComparison.Ordinal), "a scratch machine was healed");
    }

    private static async Task AbandonedKilled(Rig rig)
    {
        foreach (var (key, user) in Killers)
        {
            await using var each = await Rig.StartAsync();
            await AbandonedKilledIn(each, key, user);
        }
    }

    private static async Task AbandonedKilledIn(Rig rig, string key, string user)
    {
        var command = new Script().Says("4242 0\n");
        rig.Backend.Exec = call => Task.FromResult<IPendingExec>(call.Argv[0] == "/bin/sh"
            ? new Pending(_ => Task.FromResult<IExecSession>(command))
            : new Pending(_ =>
            {
                // The group is gone: the command's output ends with it.
                command.Ends(137);
                return Task.FromResult<IExecSession>(new Script().Ends(0));
            }));
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = rig.Runner.RunAsync(Spec(key), abandon.Token);
        await command.SecondRead.Task.WaitAsync(Bound, Ct);

        await abandon.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(Bound, Ct));
        rig.Backend.Calls.ShouldContain($"prepare m1 {user} service /usr/bin/kill -KILL -- -4242", $"the abandoned command's group in {key[..2]} was not killed by the key's killer");
        if (user != "root") rig.Backend.Calls.ShouldNotContain(c => c.StartsWith("prepare m1 root", StringComparison.Ordinal), $"a command's group in {key[..2]} was killed as root");
        rig.Backend.Calls.ShouldNotContain("stop m1", "the group kill ended the command: its machine was stopped all the same");
        rig.Backend.Calls.ShouldNotContain("remove m1", "the group kill ended the command: its machine was removed all the same");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task TimedOutKilled(Rig rig)
    {
        foreach (var (key, user) in Killers)
        {
            await using var each = await Rig.StartAsync();
            await TimedOutKilledIn(each, key, user);
        }
    }

    private static async Task TimedOutKilledIn(Rig rig, string key, string user)
    {
        var command = new Script().Says("4242 0\n");
        rig.Backend.Exec = call => Task.FromResult<IPendingExec>(call.Argv[0] == "/bin/sh"
            ? new Pending(_ => Task.FromResult<IExecSession>(command))
            // A killer that could not kill what was left (no room to fork, say).
            : new Pending(_ => Task.FromResult<IExecSession>(new Script().Ends(1))));
        var run = rig.Runner.RunAsync(Spec(key), Ct);
        await command.SecondRead.Task.WaitAsync(Bound, Ct);

        rig.Clock.Advance(Timeout);
        command.Ends(124);   // timeout's TERM ended the command; a child that ignored it may be left

        var result = await run.WaitAsync(Bound, Ct);
        result.End.ShouldBe(RunEnd.TimedOut);
        result.ExitCode.ShouldBe(124);
        var calls = rig.Backend.Calls;
        var killer = Array.IndexOf(calls, $"prepare m1 {user} service /bin/bash -c {SandboxRunner.GroupKiller} 4242");
        killer.ShouldBeGreaterThan(0, $"the group in {key[..2]} was not killed after the grace by the key's killer");
        if (user != "root") calls.ShouldNotContain(c => c.StartsWith("prepare m1 root", StringComparison.Ordinal), $"a command's group in {key[..2]} was killed as root");
        // A kept machine (a person's, a room's) is stopped, keeping its layer; a scratch one is removed.
        var fallback = key == ScratchKey ? "remove m1" : "stop m1";
        Array.IndexOf(calls, fallback).ShouldBeGreaterThan(killer, $"a killer that failed did not end the machine the command was alone in ({key[..2]})");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static async Task OutOfMemory(Rig rig)
    {
        ExecCall? command = null;
        rig.Backend.Exec = call =>
        {
            if (call.Argv[0] == "/bin/sh")
            {
                command = call;
                return Task.FromResult<IPendingExec>(new Pending(_ => Task.FromResult<IExecSession>(new Script().Says("4242 0\n").Ends(137))));
            }
            if (call.Argv[0] == "/bin/cat")
                return Task.FromResult<IPendingExec>(new Pending(_ => Task.FromResult<IExecSession>(new Script().Says("low 0\noom_kill 1\n").Ends(0))));
            throw new InvalidOperationException("No kill was expected.");
        };

        var result = await rig.Runner.RunAsync(Spec(Key), Ct).WaitAsync(Bound, Ct);

        result.End.ShouldBe(RunEnd.OutOfMemory);
        command.ShouldNotBeNull();
        command.Argv[2].ShouldContain($"done <{rig.Backend.MemoryEventsPath};", Case.Sensitive, "the wrapper did not read the backend's own memory events");
        command.Argv[2].ShouldNotContain("/sys/fs/cgroup", Case.Sensitive, "the wrapper read another backend's memory events");
        rig.Backend.Calls.ShouldContain($"prepare m1 agent service /bin/cat {rig.Backend.MemoryEventsPath}");
        rig.Backend.Audit().ShouldBeEmpty();
    }

    private static void RefusesUnplainPath(Rig rig)
    {
        foreach (var path in new[] { "/run/x; touch /tmp/owned", "/run/$(id)/memory.events", "/run/a b", "run/memory.events", "/", "", "/run/`id`", "/run/*" })
        {
            var runner = new TestRunner(rig.Settings, rig.Clock);
            Should.Throw<InvalidOperationException>(() => runner.Start(new RecordingBackend { MemoryEventsPath = path }, rig.Machines, rig.Checkpoints),
                $"the start took a memory events path the wrapper would read as shell: {path}");
            Should.Throw<InvalidOperationException>(() => runner.Machines, "a refused start was half made");
        }
        // Controls: the container backend's path, and this backend's own, start.
        new TestRunner(rig.Settings, rig.Clock).Start(new RecordingBackend { MemoryEventsPath = Containers.PodmanBackend.MemoryEvents }, rig.Machines, rig.Checkpoints);
        new TestRunner(rig.Settings, rig.Clock).Start(new RecordingBackend(), rig.Machines, rig.Checkpoints);
    }

    private static RunSpec Spec(string key) => new(key, ["echo", "hi"], null, Timeout, 1000, null);

    /// <summary>A recorded call, an exec's cut to its machine, user and kind.</summary>
    private static string Short(string call) =>
        call.StartsWith("prepare ", StringComparison.Ordinal) ? string.Join(' ', call.Split(' ').Take(4)) : call;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A prepared exec that starts as the row says.</summary>
    private sealed class Pending(Func<CancellationToken, Task<IExecSession>> start) : IPendingExec
    {
        public Task<IExecSession> StartAsync(CancellationToken deadline) => start(deadline);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A running exec whose output and exit the row writes; disposing it breaks a read that waits.</summary>
    private sealed class Script : IExecSession
    {
        private readonly Channel<(ExecStream Stream, byte[] Bytes)> _output = Channel.CreateUnbounded<(ExecStream, byte[])>();
        private readonly TaskCompletionSource<int?> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        /// <summary>Set when the reader asks for a second piece: the first one (the wrapper's line) has been taken in.</summary>
        public TaskCompletionSource SecondRead { get; } = Signal();

        public Script Says(string stdout)
        {
            _output.Writer.TryWrite((ExecStream.Stdout, Encoding.UTF8.GetBytes(stdout)));
            return this;
        }

        public Script Ends(int? exit)
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(exit);
            return this;
        }

        public async ValueTask<ExecRead> ReadAsync(Memory<byte> into, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _reads) == 2) SecondRead.TrySetResult();
            if (!await _output.Reader.WaitToReadAsync(ct) || !_output.Reader.TryRead(out var next)) return new ExecRead(ExecStream.End, 0);
            next.Bytes.CopyTo(into);
            return new ExecRead(next.Stream, next.Bytes.Length);
        }

        public ValueTask WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask CloseStdinAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public Task<int?> ExitCodeAsync(CancellationToken ct) => _exit.Task.WaitAsync(ct);

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete(new ObjectDisposedException(nameof(Script)));
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The neutral runner over the recording backend, started as a backend's runner starts it.</summary>
    private sealed class TestRunner(SandboxSettings settings, TimeProvider time) : SandboxRunner(Options.Create(settings), new NoRunnerDelays(), time, NullLogger.Instance)
    {
        public void Start(IMachineBackend backend, WorkspaceMachines machines, Checkpoints checkpoints) => Started(backend, machines, checkpoints, []);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(SandboxSettings settings, EgressSockets egress)
        {
            Egress = egress;
            Machines = new WorkspaceMachines(Backend, settings, egress, new NoRunnerDelays(), Clock, NullLogger.Instance);
            Backend.Reserved = Machines.Admission.Keys;
            Backend.Listening = egress.IsListening;
            Settings = settings;
            Checkpoints = new Checkpoints(settings, Backend, Machines, new NoRunnerDelays(), Clock, NullLogger.Instance);
            Runner = new TestRunner(settings, Clock);
            Runner.Start(Backend, Machines, Checkpoints);
        }

        public SandboxSettings Settings { get; }
        public Checkpoints Checkpoints { get; }

        public SteppedClock Clock { get; } = new();
        public RecordingBackend Backend { get; } = new();
        public EgressSockets Egress { get; }
        public WorkspaceMachines Machines { get; }
        public TestRunner Runner { get; }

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

        public async ValueTask DisposeAsync() => await Egress.DisposeAsync();
    }
}

/// <summary>
/// A clock that stands still until a test moves it (<see cref="Advance"/>): its timestamps, its wall time and every timer made from it
/// (a token's <c>CancelAfter</c>, a <c>Task.Delay</c> or <c>WaitAsync</c> on it) move only then, each timer firing once its time has come.
/// </summary>
internal sealed class SteppedClock : TimeProvider
{
    private static readonly DateTimeOffset Epoch = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly Lock _gate = new();
    private readonly List<Stepped> _timers = [];
    private long _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate) return _now;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return Epoch + TimeSpan.FromTicks(_now);
    }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Stepped(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock on, then fires each timer that is due, in the order they fall due (outside the clock's lock).</summary>
    public void Advance(TimeSpan by)
    {
        lock (_gate) _now += by.Ticks;
        while (true)
        {
            Stepped? due;
            lock (_gate) due = _timers.Where(t => t.Due <= _now).OrderBy(t => t.Due).FirstOrDefault();
            if (due is null) return;
            due.Fire();
        }
    }

    private sealed class Stepped(SteppedClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long _period;

        public long Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = clock._now + dueTime.Ticks;
                _period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Fire()
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
                if (_period > 0)
                {
                    Due += _period;
                    clock._timers.Add(this);
                }
            }
            callback(state);
        }

        public void Dispose()
        {
            lock (clock._gate) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
