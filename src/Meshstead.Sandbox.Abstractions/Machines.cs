namespace Meshstead.Sandbox.Abstractions;

// The machine backend seam, beside the exec types (Exec.cs). Public: each backend is a project of its own.

/// <summary>Whose machine a workspace key names: a person's own (<c>p-</c>), a room's (<c>r-</c>) or a scratch run's (<c>s-</c>).</summary>
public enum MachineKind { Person, Room, Scratch }

/// <summary>A machine as its backend last saw it: made and never started (or in any state that is neither of the others), running, or stopped.</summary>
public enum MachineState { Created, Running, Stopped }

/// <summary>
/// What the host wants a key's machine to be, decided once per command or pass: its key and kind, the flag for containers inside it,
/// and whether it is kept (stopped when idle, not removed).
/// </summary>
public sealed record MachineWant(string Key, MachineKind Kind, bool Containers, bool Kept);

/// <summary>
/// One machine as its backend reports it. <see cref="Key"/> is the workspace key the machine is labelled with, or null for an
/// unlabelled leftover; <see cref="IsMachine"/> is false for anything of the backend's that is not a key's machine (a helper), which
/// a pass never sleeps or keeps. <see cref="Containers"/> is the flag the machine was made with, when the look could read it (null:
/// unreadable, or not read). <see cref="ReservedBytes"/> is the memory it holds while it runs. A backend may derive its own look from
/// this one to carry what it needs to compare the machine later (<see cref="IMachineBackend.DifferenceAsync"/>).
/// </summary>
public record MachineLook(string Id, string? Key, MachineState State, bool? Containers, long ReservedBytes, bool IsMachine = true);

/// <summary>
/// One command's or one pass's decision, from <see cref="IMachineBackend.Begin"/>: whatever the backend needs to ask once and compare
/// against (the runtime image, for containers) is asked at most once within it. A pass's decision that cannot read it removes nothing;
/// a command's throws.
/// </summary>
public interface IDecision { }

/// <summary>A kept machine that could not start, or stopped as it started: the host replaces it once. The machine is confirmed not running.</summary>
public sealed class MachineCannotStartException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The machine refused to take an exec (<see cref="IMachineBackend.PrepareExecAsync"/>): it is not running, or no longer there. The
/// command never ran. For a kept key the host replaces the machine once and prepares again; otherwise, and on a second refusal, the
/// error it was is the command's: <see cref="Exception.InnerException"/> when the backend has one (the host rethrows that, so what
/// is logged and answered is what it was before the seam), else this.
/// </summary>
public sealed class MachineExecRefusedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The guest agent could not connect to the requested loopback TCP port (or the machine is not running).</summary>
public sealed class SandboxTcpConnectException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Optional capability for machine backends that can open a direct TCP tunnel into a running workspace machine.</summary>
public interface ITcpTunnelBackend
{
    bool TryGetRunningId(string key, out string id);
    Task<Stream> ConnectTcpAsync(string id, int port, CancellationToken ct);
}

/// <summary>What an exec is for, which decides what it is given besides its user and its argv.</summary>
public enum ExecKind
{
    /// <summary>The request's own command: its stdin attached, run in the workspace folder (<see cref="MachineProfile.WorkspacePath"/>).</summary>
    Command,
    /// <summary>One of the service's own short execs in the machine (a process-group kill, a read of the memory events): no stdin, the machine's own folder.</summary>
    Service,
}

/// <summary>What <c>/status</c> says about the backend: whether its machines can be made now, whether they can have containers inside, and its warnings.</summary>
/// <param name="GuestCompose">A microVM guest that runs compose stacks on its own network (<c>meshstead.guest-compose=1</c>).</param>
/// <param name="Backups">The nightly workspace backups, where the backend keeps them (microVMs).</param>
public sealed record BackendStatus(bool Present, bool Containers, IReadOnlyList<string> Warnings, bool GuestCompose = false, Protocol.BackupSummary? Backups = null);

/// <summary>How a snapshot of a workspace ended (<see cref="IWorkspaceStore.SnapshotAsync"/>).</summary>
public enum SnapshotOutcome
{
    /// <summary>Made (and, with a keep count, the older ones pruned).</summary>
    Made,
    /// <summary>A new snapshot was asked for and one of that name is there already: nothing was done.</summary>
    AlreadyThere,
    /// <summary>It ran out of its time; its partial copy was cleared (or that was tried).</summary>
    TimedOut,
    /// <summary>It failed (<see cref="SnapshotResult.ExitCode"/> says how); no copy of that name was made.</summary>
    Failed,
}

/// <summary>A snapshot's outcome, and the exit code of what made it (for the logs; null when it ran out of time).</summary>
public readonly record struct SnapshotResult(SnapshotOutcome Outcome, int? ExitCode);

/// <summary>How putting a workspace back from an undo point ended (<see cref="IWorkspaceStore.RestoreAsync"/>).</summary>
public enum RestoreOutcome
{
    /// <summary>The workspace is as it was at the undo point.</summary>
    Restored,
    /// <summary>The undo point is not there: the workspace's files were not touched.</summary>
    NotThere,
    /// <summary>Putting it back started and did not finish: the workspace's files were changed.</summary>
    HalfRestored,
    /// <summary>Putting it back failed before anything of the workspace was changed: its files are as they were.</summary>
    Failed,
}

/// <summary>A restore's outcome, and the exit code of what ran it (for the logs).</summary>
public readonly record struct RestoreResult(RestoreOutcome Outcome, int ExitCode);

/// <summary>
/// The workspaces' own storage, apart from their machines: a machine is removed and made again, a workspace stays until it is
/// deleted. It holds each key's files and its undo points; nothing a machine runs can read, change or delete an undo point. Every
/// bound is the caller's (<paramref name="limit"/> where there is one, else the token).
/// </summary>
public interface IWorkspaceStore
{
    /// <summary>Every workspace key that has storage of this service's, each once.</summary>
    Task<IReadOnlyList<string>> KeysAsync(CancellationToken ct);

    /// <summary>Whether the key's workspace is there. Nothing is made for it.</summary>
    Task<bool> ExistsAsync(string key, CancellationToken ct);

    /// <summary>Makes the key's workspace and its undo points' storage, each unless it is there.</summary>
    Task EnsureAsync(string key, CancellationToken ct);

    /// <summary>Deletes the key's workspace and its undo points. One that is not there is not an error.</summary>
    Task DeleteAsync(string key, CancellationToken ct);

    /// <summary>
    /// Copies the workspace as it is now to undo point <paramref name="name"/>: kept when it is there already unless
    /// <paramref name="replace"/>; then, with <paramref name="keep"/> above 0, drops the undo points older than
    /// <paramref name="maxAgeMinutes"/> and all but the newest <paramref name="keep"/>. Within <paramref name="limit"/>; one that runs out
    /// of it is <see cref="SnapshotOutcome.TimedOut"/> (unless <paramref name="ct"/> was cancelled, which throws).
    /// </summary>
    Task<SnapshotResult> SnapshotAsync(string key, string name, bool replace, int keep, int maxAgeMinutes, TimeSpan limit, CancellationToken ct);

    /// <summary>
    /// Empties the workspace and puts undo point <paramref name="id"/> back in it, owners and modes as they were, within
    /// <paramref name="limit"/>. Its machine must not be running. Throws when it cannot say how it ended.
    /// </summary>
    Task<RestoreResult> RestoreAsync(string key, string id, TimeSpan limit);

    /// <summary>Whether undo point <paramref name="id"/> is there, looked at without making anything. Throws when it cannot look.</summary>
    Task<bool> HasAsync(string key, string id, TimeSpan limit, CancellationToken ct);

    /// <summary>Whether the key has both its workspace and its undo points' storage; nothing is made for either.</summary>
    Task<bool> HasStorageAsync(string key, CancellationToken ct);

    /// <summary>
    /// Removes the named undo points (names, not paths); one that is not there is not an error. The key's storage must be there
    /// (<see cref="HasStorageAsync"/>). Returns 0 when done, else the exit code of what failed.
    /// </summary>
    Task<int> DeleteCheckpointsAsync(string key, IReadOnlyList<string> names, TimeSpan limit, CancellationToken ct);
}

/// <summary>
/// A workspace store whose "before undo" undo point can be a hard link of the workspace's own image file, sharing its inode,
/// instead of a full copy: made with the key's machine off, immediately before the restore replaces the image by rename, so the
/// link costs no time or space and the redo is the inode the workspace had. A store whose undo points are not image files (a
/// container backend's archives) keeps a full copy through <see cref="IWorkspaceStore.SnapshotAsync"/>.
/// </summary>
public interface IHardLinkBeforeUndo
{
    /// <summary>
    /// Hard-links the workspace's image to undo point <paramref name="name"/>, within <paramref name="limit"/> (the image is
    /// fsynced first, the link lands by a rename over a name of its own, the folders are fsynced; the image itself is not
    /// copied). The key's machine must not be running. <see cref="SnapshotOutcome.AlreadyThere"/> when
    /// <paramref name="name"/> is there and <paramref name="replace"/> is false; <see cref="SnapshotOutcome.Failed"/> when the
    /// image is missing, the machine is running, or the link could not be made; <see cref="SnapshotOutcome.TimedOut"/> past
    /// <paramref name="limit"/>. A cancelled <paramref name="ct"/> throws.
    /// </summary>
    Task<SnapshotResult> LinkBeforeUndoAsync(string key, string name, bool replace, TimeSpan limit, CancellationToken ct);
}

/// <summary>
/// Where the host makes each key's network socket for the backend's machines: a folder of sockets only, which the placement owns
/// and the key's machine alone reaches, and the modes it is made with. The host makes, listens on and deletes them (<see cref="EgressSockets"/>).
/// </summary>
public interface IEgressPlacement
{
    /// <summary>The key's socket folder, as the service sees it. The key is a checked workspace key.</summary>
    string FolderPath(string key);

    /// <summary>The egress folder as the host sees it (the path the service's warnings and log name, which an operator fixes there), as a full path.</summary>
    string DirectoryOnHost { get; }

    /// <summary>The socket's file name in its folder.</summary>
    string SocketName { get; }

    /// <summary>The folder's mode: what the machine's side needs to pass through it.</summary>
    UnixFileMode FolderMode { get; }

    /// <summary>The socket's mode, set before it listens: what the machine's side needs to connect.</summary>
    UnixFileMode SocketMode { get; }
}

/// <summary>The socket names the placements use, where more than one project needs them.</summary>
public static class EgressSocketNames
{
    /// <summary>
    /// A workspace container's socket in its key's folder (<c>ContainerEgressPlacement.SocketName</c>), which the service's egress
    /// settings also measure the longest socket path with.
    /// </summary>
    public const string Container = "egress.sock";
}

/// <summary>
/// The machine lifecycle of one backend (containers, microVMs). The host owns every decision (the per-key locks, admission, idle
/// policy, the start pass, the socket rules, the exec flow and its clocks); a backend only looks, compares, makes, starts, stops,
/// removes and runs, each call in the order the host makes it.
/// </summary>
public interface IMachineBackend
{
    /// <summary>The backend's name, for logs and status.</summary>
    string Name { get; }

    /// <summary>
    /// The machine's own cgroup v2 memory events file, as a process inside it sees it: its <c>oom_kill</c> line counts what the memory
    /// limit killed in the machine. The host's wrapper and its memory read name it.
    /// </summary>
    string MemoryEventsPath { get; }

    /// <summary>The memory a running machine of this backend holds, reserved against the total before it is made or started.</summary>
    long ReserveBytes { get; }

    IWorkspaceStore Workspaces { get; }

    /// <summary>Where the host makes each key's network socket for this backend's machines.</summary>
    IEgressPlacement Egress { get; }

    /// <summary>What <c>/status</c> says about the backend now. Throws when it cannot say.</summary>
    Task<BackendStatus> StatusAsync(CancellationToken ct);

    /// <summary>A new decision for one command (<paramref name="pass"/> false) or one pass. Asks nothing until a call needs it.</summary>
    IDecision Begin(bool pass);

    /// <summary>Every machine of this service's, in any state, in the backend's own order (the idle pass and the start pass).</summary>
    Task<IReadOnlyList<MachineLook>> ListAsync(CancellationToken ct);

    /// <summary>The key's machine as the backend says now, or null when it has none.</summary>
    Task<MachineLook?> LookAsync(string key, CancellationToken ct);

    /// <summary>A listed machine as the backend says now (its list was read before the key's lock), or null when it is gone.</summary>
    Task<MachineLook?> LookAgainAsync(MachineLook listed, CancellationToken ct);

    /// <summary>
    /// What makes the machine unfit for <paramref name="want"/>, by name (never a value), or null when it matches. For a kept machine
    /// that includes its image no longer being the current one. Only a look from this backend's own <see cref="LookAsync"/> or
    /// <see cref="LookAgainAsync"/> can be compared; any other (one from <see cref="ListAsync"/>, or another backend's) is an
    /// <see cref="ArgumentException"/>.
    /// </summary>
    Task<string?> DifferenceAsync(MachineLook machine, MachineWant want, IDecision decision, CancellationToken ct);

    /// <summary>
    /// Makes and starts the key's machine: the image, then the workspace, then <paramref name="beforeMachine"/> (the host's network
    /// socket), then the machine. Throws only once the machine is confirmed not running (else the host's release leaves it running and
    /// unreserved). Returns its id. The container backend has a known, pre-existing gap here: a failed create whose removal times out
    /// or throws still throws, with the machine possibly running and its socket open (see <c>PodmanBackend.CreateAsync</c>); a new
    /// backend must meet the contract strictly. A backend whose bounded removal can fail after a make that threw (a VMM that is not
    /// reaped) says so through <see cref="RunsAfterFailedMakeAsync"/>, and the host keeps that machine's memory.
    /// </summary>
    Task<string> CreateAsync(MachineWant want, IDecision decision, Func<Task> beforeMachine, CancellationToken ct);

    /// <summary>
    /// Asked by the host only after <see cref="CreateAsync"/> threw: whether the key's machine runs on regardless, because its removal
    /// could not be confirmed. The host then keeps the memory it reserved for it (releasing it would leave a running machine unreserved
    /// for good); a machine that does not run releases it. Throws when the backend cannot say (taken as running: the idle pass releases
    /// what no machine runs behind). The default says no, which is the container backend's known gap (asking the engine would change
    /// its calls).
    /// </summary>
    Task<bool> RunsAfterFailedMakeAsync(string key, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Starts a kept machine that matches. <see cref="MachineCannotStartException"/> when it could not start or stopped as it did;
    /// any other failure is the command's error, the machine left as it is.
    /// </summary>
    Task StartAsync(string id, MachineWant want, IDecision decision, CancellationToken ct);

    /// <summary>
    /// Whether the backend refuses to start any machine for the key (a takeover quarantine: its machine was compromised and nothing is
    /// booted for the key until an administrator releases it). The host then gives the key no network socket, and closes the one it
    /// has once the key's machine is confirmed not running: a socket kept for a key that is refused would stay a working endpoint
    /// under that key's standing approvals. The default says no (the container backend has no such state).
    /// </summary>
    bool Refuses(string key) => false;

    /// <summary>
    /// Whether a kept machine that is found not running under a command (it stopped between the host's ensure and the exec) is started
    /// again, its writable layer kept, rather than replaced. For a backend whose machine that booted has a good layer (a crash leaves
    /// a journal to replay, not a broken layer): its own <see cref="StartAsync"/> then decides, by its own rules, when a layer is lost.
    /// </summary>
    bool WakesAHealedMachine => false;

    /// <summary>Stops the machine, within the backend's own bound; true only when it is confirmed not running (or gone).</summary>
    Task<bool> StopConfirmedAsync(string id, string key);

    /// <summary>
    /// Before a running machine is removed and its workspace kept: what its commands wrote and the guest still holds in memory is on the
    /// workspace's disk after this, as far as the guest answers; it may be stopped by it. A container writes through the host, so it needs none.
    /// </summary>
    Task FlushAsync(string id, string key) => Task.CompletedTask;

    /// <summary>Removes the machine and its writable layer, never the workspace, within the backend's own bound; true when it is gone.</summary>
    Task<bool> RemoveAsync(string id, string? key);

    /// <summary>
    /// Phase one of an exec, under <paramref name="budget"/>: the machine takes the command as <paramref name="user"/> and starts
    /// nothing. Its environment is the machine's (<see cref="MachineProfile"/>'s variables); <paramref name="extraEnvironment"/>,
    /// when given, is fixed text of the service's own making appended to it on this one exec, and null asks for exactly the
    /// machine's, as every exec before it had. A machine that refuses it (not running, gone) is
    /// <see cref="MachineExecRefusedException"/>; the budget running out is <see cref="OperationCanceledException"/>; anything
    /// else is the error it was. Phase two is <see cref="IPendingExec.StartAsync"/>, under the request's deadline.
    /// </summary>
    Task<IPendingExec> PrepareExecAsync(string id, ExecUser user, IReadOnlyList<string> argv, ExecKind kind, CancellationToken budget,
        IReadOnlyList<string>? extraEnvironment);

    /// <summary>Who ends a command's process group in the key's machine: its root where a command can have root processes, else the agent.</summary>
    ExecUser KillerOf(string key) => MachineProfile.KillerOf(key);

    /// <summary>Whether the machine is gone or no longer running. Throws when the backend cannot say within its bound.</summary>
    Task<bool> IsGoneAsync(string id, CancellationToken ct);

    /// <summary>Whether the machine runs only its own infrastructure (its init, its forwarder). Throws when it cannot say.</summary>
    Task<bool> OnlyInfrastructureAsync(string id, CancellationToken ct);

    /// <summary>Whether the machine has more than <paramref name="over"/> process ids in use; false when it cannot say.</summary>
    Task<bool> OutOfProcessIdsAsync(string id, long over, CancellationToken ct);

    /// <summary>The writable layer's size of each key's machine; a key the backend could not measure is left out. Never throws.</summary>
    Task<IReadOnlyDictionary<string, long?>> DiskBytesAsync(IReadOnlyCollection<string> keys);
}
