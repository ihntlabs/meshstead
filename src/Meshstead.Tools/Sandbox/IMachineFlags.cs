namespace Meshstead.Tools;

/// <summary>
/// Whether the agent a workspace key belongs to may run containers inside its machine, read for every request the core sends the
/// sandbox about that key (<see cref="MachineHeaderHandler"/>). Registered as a singleton, because the singleton
/// <see cref="SandboxClient"/> reads it; an implementation over Marten opens its own query session for each read. The host registers
/// its own; until it does, <see cref="NoMachineFlags"/> says nothing for every key.
/// </summary>
public interface IMachineFlags
{
    /// <summary>
    /// The flag for the key, or null when there is none to send: a scratch key, or a key of a kind that has no flag. A person's key for
    /// an agent that is not stored reads as false; a room's key is true when any agent of the room has the flag, and false for a room that
    /// is not stored. Throws when the flag could not be read; the request is then not sent.
    /// </summary>
    Task<bool?> ForKeyAsync(string key, CancellationToken ct);
}

/// <summary>The flags registered when the host registers none: there is no flag for any key, so no header is sent and the sandbox leaves every machine as it is.</summary>
public sealed class NoMachineFlags : IMachineFlags
{
    public Task<bool?> ForKeyAsync(string key, CancellationToken ct) => Task.FromResult<bool?>(null);
}
