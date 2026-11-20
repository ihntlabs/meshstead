namespace Meshstead.Sandbox.Abstractions;

// The machine backend seam. It is compiled into the host for now, in the seam's namespace, so the host's project references stay
// as they are; it moves into the Meshstead.Sandbox.Abstractions project, beside the exec types, with the project split.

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
/// The workspaces' own storage, apart from their machines: a machine is removed and made again, a workspace stays until it is
/// deleted.
/// </summary>
public interface IWorkspaceStore
{
    /// <summary>Every workspace key that has storage of this service's, each once.</summary>
    Task<IReadOnlyList<string>> KeysAsync(CancellationToken ct);

    /// <summary>Deletes the key's workspace and its undo points. One that is not there is not an error.</summary>
    Task DeleteAsync(string key, CancellationToken ct);
}

/// <summary>
/// The machine lifecycle of one backend (containers, microVMs). The host owns every decision (the per-key locks, admission, idle
/// policy, the start pass, the socket rules); a backend only looks, compares, makes, starts, stops and removes, each call in the order
/// the host makes it.
/// </summary>
public interface IMachineBackend
{
    /// <summary>The backend's name, for logs and status.</summary>
    string Name { get; }

    /// <summary>The memory a running machine of this backend holds, reserved against the total before it is made or started.</summary>
    long ReserveBytes { get; }

    IWorkspaceStore Workspaces { get; }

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
    /// backend must meet the contract strictly.
    /// </summary>
    Task<string> CreateAsync(MachineWant want, IDecision decision, Func<Task> beforeMachine, CancellationToken ct);

    /// <summary>
    /// Starts a kept machine that matches. <see cref="MachineCannotStartException"/> when it could not start or stopped as it did;
    /// any other failure is the command's error, the machine left as it is.
    /// </summary>
    Task StartAsync(string id, MachineWant want, IDecision decision, CancellationToken ct);

    /// <summary>Stops the machine, within the backend's own bound; true only when it is confirmed not running (or gone).</summary>
    Task<bool> StopConfirmedAsync(string id, string key);

    /// <summary>Removes the machine and its writable layer, never the workspace, within the backend's own bound; true when it is gone.</summary>
    Task<bool> RemoveAsync(string id, string? key);

    /// <summary>Whether the machine is gone or no longer running. Throws when the backend cannot say within its bound.</summary>
    Task<bool> IsGoneAsync(string id, CancellationToken ct);

    /// <summary>Whether the machine runs only its own infrastructure (its init, its forwarder). Throws when it cannot say.</summary>
    Task<bool> OnlyInfrastructureAsync(string id, CancellationToken ct);

    /// <summary>Whether the machine has more than <paramref name="over"/> process ids in use; false when it cannot say.</summary>
    Task<bool> OutOfProcessIdsAsync(string id, long over, CancellationToken ct);

    /// <summary>The writable layer's size of each key's machine; a key the backend could not measure is left out. Never throws.</summary>
    Task<IReadOnlyDictionary<string, long?>> DiskBytesAsync(IReadOnlyCollection<string> keys);
}
