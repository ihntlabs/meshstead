using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.Tests.Machines;

/// <summary>
/// A machine backend with no engine behind it: it keeps its machines in a table, records every call the host makes (in order, with
/// its key arguments), does what the test tells it to, and holds the host to the seam's contract (<see cref="Audit"/>).
/// </summary>
internal sealed class RecordingBackend : IMachineBackend, IWorkspaceStore
{
    private readonly object _gate = new();
    private readonly List<string> _calls = [];
    private readonly Dictionary<string, MachineLook> _machines = new(StringComparer.Ordinal);
    private int _made;

    /// <summary>What the host's admission holds now (the test wires it to the host under test); read when a machine is made, and by <see cref="Audit"/>.</summary>
    public Func<IReadOnlyList<string>> Reserved { get; set; } = () => [];

    /// <summary>Whether the host listens on the key's network socket now (the test wires it to the host's sockets); read as a machine is made or started.</summary>
    public Func<string, bool> Listening { get; set; } = _ => false;

    /// <summary>The difference <see cref="DifferenceAsync"/> answers; null: the machine matches.</summary>
    public string? Difference { get; set; }

    /// <summary>When set, <see cref="CreateAsync"/> throws it once the host's socket is made (the machine confirmed not running, unless <see cref="CreateLeavesRunning"/>).</summary>
    public Exception? CreateFails { get; set; }

    /// <summary>A create that throws while its machine runs: a backend breaking the contract, which <see cref="Audit"/> must catch.</summary>
    public bool CreateLeavesRunning { get; set; }

    /// <summary>When true, <see cref="StartAsync"/> answers <see cref="MachineCannotStartException"/> and the machine stays stopped.</summary>
    public bool StartFails { get; set; }

    /// <summary>What <see cref="Refuses"/> answers for every key: a quarantine (the backend boots nothing for the key).</summary>
    public bool Refusing { get; set; }

    /// <summary>
    /// When true, <see cref="CreateAsync"/> (once the host's socket is made) and <see cref="StartAsync"/> quarantine the key: it is
    /// <see cref="Refusing"/> from then on, and the call throws a plain <see cref="InvalidOperationException"/> (not a
    /// <see cref="MachineCannotStartException"/>), its machine not running unless <see cref="CreateLeavesRunning"/>.
    /// </summary>
    public bool Quarantines { get; set; }

    /// <summary>When false, a stop is not confirmed and the machine keeps running.</summary>
    public bool StopConfirms { get; set; } = true;

    /// <summary>When false, a removal is not confirmed and the machine stays as it is (a removal that timed out).</summary>
    public bool RemoveConfirms { get; set; } = true;

    /// <summary>What <see cref="IMachineBackend.WakesAHealedMachine"/> answers.</summary>
    public bool WakesAHealedMachine { get; set; }

    /// <summary>When set, <see cref="LookAsync"/> waits for it (holding whatever lock its caller holds); <see cref="LookEntered"/> says it is waiting.</summary>
    public TaskCompletionSource? LookGate { get; set; }

    public TaskCompletionSource LookEntered { get; private set; } = NewSignal();

    /// <summary>When true, <see cref="RunsAfterFailedMakeAsync"/> cannot say (the engine stopped answering).</summary>
    public bool CannotSayIfRunning { get; set; }

    public string Name => "recording";

    /// <summary>The memory events file the host's wrapper and its memory read name: the backend's, not the container one.</summary>
    public string MemoryEventsPath { get; init; } = "/run/recording/memory.events";

    public long ReserveBytes => 1024 * 1024;

    public IWorkspaceStore Workspaces => this;

    /// <summary>The decision rows make their sockets with the host's own placement; this backend places none.</summary>
    public IEgressPlacement Egress => throw new NotSupportedException("The recording backend places no sockets.");

    /// <summary>
    /// What an exec does, by the call (see <see cref="PrepareExecAsync"/>); null: no exec is expected, and one is a failure of the row.
    /// </summary>
    public Func<ExecCall, Task<IPendingExec>>? Exec { get; set; }

    public Task<BackendStatus> StatusAsync(CancellationToken ct) => Task.FromResult(new BackendStatus(true, false, []));

    /// <summary>Records <c>prepare &lt;id&gt; &lt;user&gt; &lt;kind&gt; &lt;argv&gt;</c>, then does what <see cref="Exec"/> says.</summary>
    public Task<IPendingExec> PrepareExecAsync(string id, ExecUser user, IReadOnlyList<string> argv, ExecKind kind, CancellationToken budget,
        IReadOnlyList<string>? extraEnvironment)
    {
        Record($"prepare {id} {user.ToString().ToLowerInvariant()} {kind.ToString().ToLowerInvariant()} {string.Join(' ', argv)}");
        var exec = Exec ?? throw new InvalidOperationException("The row expected no exec.");
        return exec(new ExecCall(id, user, argv, kind, budget));
    }

    /// <summary>The calls since the last <see cref="Clear"/>.</summary>
    public string[] Calls
    {
        get
        {
            lock (_gate) return [.. _calls];
        }
    }

    public void Clear()
    {
        lock (_gate) _calls.Clear();
    }

    /// <summary>
    /// The contract breaches the host now stands on: a machine that runs while the host holds no memory for its key (the host
    /// releases on a throw from <see cref="CreateAsync"/> or <see cref="StartAsync"/>, so either must throw only once its machine is
    /// confirmed not running).
    /// </summary>
    public string[] Audit()
    {
        var reserved = Reserved();
        lock (_gate)
            return [.. _machines.Values.Where(m => m.State == MachineState.Running && !reserved.Contains(m.Key!)).Select(m => $"{m.Key} runs with no memory reserved")];
    }

    /// <summary>The key's machine stops behind the host's back (it crashed, or the engine stopped it): nothing is recorded.</summary>
    public void StopBehindTheHost(string key)
    {
        lock (_gate)
            if (_machines.TryGetValue(key, out var m)) _machines[key] = m with { State = MachineState.Stopped };
    }

    /// <summary>The machine's state, as the backend has it.</summary>
    public MachineState? StateOf(string key)
    {
        lock (_gate) return _machines.TryGetValue(key, out var m) ? m.State : null;
    }

    private void Record(string call)
    {
        lock (_gate) _calls.Add(call);
    }

    private void Set(string key, string id, MachineState state, bool containers)
    {
        lock (_gate) _machines[key] = new MachineLook(id, key, state, containers, ReserveBytes);
    }

    private MachineLook? ById(string id)
    {
        lock (_gate) return _machines.Values.FirstOrDefault(m => m.Id == id);
    }

    public IDecision Begin(bool pass) => new Decision();

    /// <summary>As a backend that keeps its machines' state itself answers: the table's, with no call recorded.</summary>
    public bool Refuses(string key) => Refusing;

    public Task<bool> RunsAfterFailedMakeAsync(string key, CancellationToken ct)
    {
        if (CannotSayIfRunning) throw new IOException("The backend did not answer.");
        lock (_gate) return Task.FromResult(_machines.TryGetValue(key, out var m) && m.State == MachineState.Running);
    }

    public Task<IReadOnlyList<MachineLook>> ListAsync(CancellationToken ct)
    {
        Record("list");
        lock (_gate) return Task.FromResult<IReadOnlyList<MachineLook>>([.. _machines.Values]);
    }

    public async Task<MachineLook?> LookAsync(string key, CancellationToken ct)
    {
        Record("look");
        if (LookGate is { } gate)
        {
            LookEntered.TrySetResult();
            await gate.Task.WaitAsync(ct);
        }
        lock (_gate) return _machines.GetValueOrDefault(key);
    }

    public Task<MachineLook?> LookAgainAsync(MachineLook listed, CancellationToken ct)
    {
        Record($"look again {listed.Id}");
        return Task.FromResult(ById(listed.Id));
    }

    public Task<string?> DifferenceAsync(MachineLook machine, MachineWant want, IDecision decision, CancellationToken ct)
    {
        Record($"difference {machine.Id}");
        return Task.FromResult(Difference);
    }

    public async Task<string> CreateAsync(MachineWant want, IDecision decision, Func<Task> beforeMachine, CancellationToken ct)
    {
        await beforeMachine();
        // Taken where the machine would be made: after the host's socket, which the machine binds.
        Record($"create reserved={Reserved().Contains(want.Key)} socket={YesNo(Listening(want.Key))}");
        var id = $"m{Interlocked.Increment(ref _made)}";
        if (Quarantines)
        {
            Refusing = true;
            if (CreateLeavesRunning) Set(want.Key, id, MachineState.Running, want.Containers);
            throw new InvalidOperationException("The machine was taken over.");
        }
        if (CreateFails is { } failure)
        {
            if (CreateLeavesRunning) Set(want.Key, id, MachineState.Running, want.Containers);
            throw failure;
        }
        Set(want.Key, id, MachineState.Running, want.Containers);
        return id;
    }

    public Task StartAsync(string id, MachineWant want, IDecision decision, CancellationToken ct)
    {
        Record($"start {id} socket={YesNo(Listening(want.Key))}");
        if (Quarantines || Refusing)
        {
            Refusing = true;
            if (CreateLeavesRunning) Set(want.Key, id, MachineState.Running, want.Containers);
            throw new InvalidOperationException("The machine was taken over.");
        }
        if (StartFails) throw new MachineCannotStartException("It could not start.");
        Set(want.Key, id, MachineState.Running, want.Containers);
        return Task.CompletedTask;
    }

    public Task<bool> StopConfirmedAsync(string id, string key)
    {
        Record($"stop {id}");
        if (!StopConfirms) return Task.FromResult(false);
        if (ById(id) is { } m) Set(key, id, MachineState.Stopped, m.Containers ?? false);
        return Task.FromResult(true);
    }

    public Task<bool> RemoveAsync(string id, string? key)
    {
        Record($"remove {id}");
        if (!RemoveConfirms) return Task.FromResult(false);
        lock (_gate)
            foreach (var m in _machines.Values.Where(m => m.Id == id).ToList())
                _machines.Remove(m.Key!);
        return Task.FromResult(true);
    }

    public Task<bool> IsGoneAsync(string id, CancellationToken ct) => Task.FromResult(ById(id) is not { State: MachineState.Running });

    public Task<bool> OnlyInfrastructureAsync(string id, CancellationToken ct)
    {
        Record($"processes {id}");
        return Task.FromResult(true);
    }

    public Task<bool> OutOfProcessIdsAsync(string id, long over, CancellationToken ct)
    {
        Record($"pids {id}");
        return Task.FromResult(false);
    }

    public Task<IReadOnlyDictionary<string, long?>> DiskBytesAsync(IReadOnlyCollection<string> keys)
    {
        Record("disk");
        return Task.FromResult<IReadOnlyDictionary<string, long?>>(keys.ToDictionary(k => k, _ => (long?)1, StringComparer.Ordinal));
    }

    Task<IReadOnlyList<string>> IWorkspaceStore.KeysAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);

    Task IWorkspaceStore.DeleteAsync(string key, CancellationToken ct) => Task.CompletedTask;

    Task<bool> IWorkspaceStore.ExistsAsync(string key, CancellationToken ct) => Task.FromResult(true);

    Task IWorkspaceStore.EnsureAsync(string key, CancellationToken ct) => Task.CompletedTask;

    Task<SnapshotResult> IWorkspaceStore.SnapshotAsync(string key, string name, bool replace, int keep, int maxAgeMinutes, TimeSpan limit, CancellationToken ct) =>
        throw new NotSupportedException("The decision rows make no undo points.");

    Task<RestoreResult> IWorkspaceStore.RestoreAsync(string key, string id, TimeSpan limit) => throw new NotSupportedException("The decision rows make no undo points.");

    Task<bool> IWorkspaceStore.HasAsync(string key, string id, TimeSpan limit, CancellationToken ct) => throw new NotSupportedException("The decision rows make no undo points.");

    Task<bool> IWorkspaceStore.HasStorageAsync(string key, CancellationToken ct) => throw new NotSupportedException("The decision rows make no undo points.");

    Task<int> IWorkspaceStore.DeleteCheckpointsAsync(string key, IReadOnlyList<string> names, TimeSpan limit, CancellationToken ct) =>
        throw new NotSupportedException("The decision rows make no undo points.");

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Decision : IDecision;
}

/// <summary>One exec the host asked the recording backend for: its machine, user, argv, kind, and the token phase one runs under.</summary>
internal sealed record ExecCall(string Id, ExecUser User, IReadOnlyList<string> Argv, ExecKind Kind, CancellationToken Budget);
