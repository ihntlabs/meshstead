using System.Globalization;
using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>What the bounds of the service's container say: a refusal (null when the microVMs fit) and warnings.</summary>
public sealed record BoundsReport(string? Refusal, IReadOnlyList<string> Warnings);

/// <summary>
/// The doctor's check 4 (the plan's section 6), run by the backend when the service starts: every microVM is the service's child, inside the
/// service's container, so the container's memory cap bounds the service and all its machines together, and nothing else bounds a
/// machine but its own guest RAM. So no machine is run without a bound that fits: <c>Sandbox:TotalMemoryMb</c> is set (admission sums
/// every running machine's memory against it), the container's <c>memory.max</c> is a number at least 512 MiB above it (room for the
/// service itself), and <c>memory.swap.max</c> is 0. A <c>cpu.max</c> of <c>max</c> is a warning only. Read from the cgroup folder
/// given (the service's own: <see cref="OwnFolder"/>).
/// </summary>
public static class ContainerBounds
{
    public const string NoRoom = "The sandbox service's memory cap leaves no room for its machines. Run deploy/vm/setup.sh, which sets it.";
    public const string NoCpuCap = "The sandbox service has no CPU cap, so its machines together can take every CPU of this computer.";

    /// <summary>The service's own memory beside its machines', in MiB, which the container's cap must leave above the total.</summary>
    public const int ServiceMb = 512;

    private const long MiB = 1024 * 1024;

    /// <summary>The cgroup folder of this process: <c>/sys/fs/cgroup</c> and its own path in <c>/proc/self/cgroup</c> (<c>0::/</c> in a container).</summary>
    public static string OwnFolder()
    {
        var line = File.ReadLines("/proc/self/cgroup").FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))
            ?? throw new IOException("This process is not in a cgroup v2 hierarchy.");
        var path = line[3..].Trim();
        return path is "/" or "" ? "/sys/fs/cgroup" : Path.Join("/sys/fs/cgroup", path);
    }

    public static BoundsReport Check(SandboxSettings settings, string folder)
    {
        var warnings = new List<string>();
        try
        {
            if (Read(folder, "cpu.max") is { } cpu && cpu.StartsWith("max", StringComparison.Ordinal)) warnings.Add(NoCpuCap);
        }
        catch (IOException)
        {
            warnings.Add(NoCpuCap);
        }
        if (settings.TotalMemoryMb <= 0) return new BoundsReport(NoRoom, warnings);
        try
        {
            if (!long.TryParse(Read(folder, "memory.max"), NumberStyles.None, CultureInfo.InvariantCulture, out var max)
                || max < (settings.TotalMemoryMb + (long)ServiceMb) * MiB)
                return new BoundsReport(NoRoom, warnings);
            if (Read(folder, "memory.swap.max") != "0") return new BoundsReport(NoRoom, warnings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new BoundsReport(NoRoom, warnings);
        }
        return new BoundsReport(null, warnings);
    }

    private static string? Read(string folder, string name)
    {
        var path = Path.Join(folder, name);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : throw new FileNotFoundException(name);
    }
}
