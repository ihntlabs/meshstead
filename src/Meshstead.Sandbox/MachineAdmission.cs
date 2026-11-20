using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox;

/// <summary>A start refused because the running containers' memory would pass <see cref="SandboxSettings.TotalMemoryMb"/>. Its message is the sentence the agent gets.</summary>
sealed class MachineRefusedException(string sentence) : Exception(sentence);

/// <summary>
/// The sum check of the memory that running workspace containers may hold together (<see cref="SandboxSettings.TotalMemoryMb"/>),
/// for every key. A container's memory is reserved under its key before it is made or started, recorded from inspect for one
/// found running at the service's start, and released once it is confirmed stopped or gone. One lock is held for the check and
/// the in-memory change only, never around an engine call, so two keys racing for the last room cannot both get it.
/// </summary>
sealed class MachineAdmission(SandboxSettings settings)
{
    private const long MiB = 1024 * 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _reserved = new(StringComparer.Ordinal);

    /// <summary>The refusal, a 409 whose title the agent gets as it is.</summary>
    public static string Refusal(long usedMb, long totalMb, long needMb) =>
        $"This machine can't start now: running machines already use {usedMb} MB of the {totalMb} MB the sandbox has, and it needs {needMb} MB. It can start once another machine goes to sleep.";

    /// <summary>
    /// Reserves <paramref name="bytes"/> for the key's container, or throws <see cref="MachineRefusedException"/> when the sum would
    /// pass the total. A key that holds a reservation keeps it: its container is counted once.
    /// </summary>
    public void Reserve(string key, long bytes)
    {
        lock (_gate)
        {
            if (_reserved.ContainsKey(key)) return;
            long used = 0;
            foreach (var held in _reserved.Values) used += held;
            if (settings.TotalMemoryMb > 0 && used + bytes > settings.TotalMemoryMb * MiB)
                throw new MachineRefusedException(Refusal(used / MiB, settings.TotalMemoryMb, bytes / MiB));
            _reserved[key] = bytes;
        }
    }

    /// <summary>Records a container that is running already (found at the service's start, or one whose stop was not confirmed): no check.</summary>
    public void Hold(string key, long bytes)
    {
        lock (_gate) _reserved[key] = bytes;
    }

    /// <summary>
    /// Records a container found running under a command with no reservation (one whose make or start threw while it ran on): no check,
    /// and a key that holds a reservation keeps it. True when it was not held.
    /// </summary>
    public bool HoldIfMissing(string key, long bytes)
    {
        lock (_gate) return _reserved.TryAdd(key, bytes);
    }

    public void Release(string key)
    {
        lock (_gate) _reserved.Remove(key);
    }

    /// <summary>The keys that hold a reservation now (a snapshot), for the idle pass's reconcile.</summary>
    public IReadOnlyList<string> Keys()
    {
        lock (_gate) return [.. _reserved.Keys];
    }

    /// <summary>The bytes reserved now (tests look at it).</summary>
    internal long ReservedBytes
    {
        get
        {
            lock (_gate)
            {
                long used = 0;
                foreach (var held in _reserved.Values) used += held;
                return used;
            }
        }
    }
}
