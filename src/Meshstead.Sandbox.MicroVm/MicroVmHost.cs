using System.Text;
using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// What the microVM backend needs of the computer it runs on, checked when the service starts (the doctor's checks 2 to 4, the plan's section 6)
/// and used from then on: whether <c>/dev/kvm</c> is this service's to use, whether the service's container bounds its machines, and
/// how a machine's VMM is spawned. The product's is <see cref="MicroVmHost"/>; a test host gives its own.
/// </summary>
internal interface IMicroVmHost
{
    /// <summary>Null when this process can run microVMs; otherwise the failing check's sentence.</summary>
    string? KvmProblem(SandboxSettings settings);

    BoundsReport Bounds(SandboxSettings settings);

    IVmmLauncher Launcher { get; }

    /// <summary>The bytes free to this process on the file system that holds <paramref name="path"/> (the VM folder: the undo points' floor).</summary>
    long FreeBytes(string path) => new DriveInfo(path).AvailableFreeSpace;
}

/// <summary>The product's: <see cref="KvmProbe"/>, <see cref="ContainerBounds"/> on this process's own cgroup, and <see cref="VmmLauncher"/>.</summary>
internal sealed class MicroVmHost : IMicroVmHost
{
    public string? KvmProblem(SandboxSettings settings) => KvmProbe.Check(settings.KvmGid);

    public BoundsReport Bounds(SandboxSettings settings)
    {
        string folder;
        try
        {
            folder = ContainerBounds.OwnFolder();
        }
        catch (IOException)
        {
            return new BoundsReport(ContainerBounds.NoRoom, []);
        }
        return ContainerBounds.Check(settings, folder);
    }

    public IVmmLauncher Launcher { get; } = new VmmLauncher();
}

/// <summary>The microVM backend's settings, checked when the service starts: each one it cannot use stops the start with a sentence that names it.</summary>
public static class MicroVmSettings
{
    /// <summary>A socket's path, its last byte included, fits in <c>sun_path</c> (108 bytes with the closing zero).</summary>
    private const int MaxSocketPathBytes = 107;

    public const string NotInEgress =
        "Sandbox:VmDirectory must be a full path inside Sandbox:EgressDirectory (by default it is <EgressDirectory>/vm): the machines' sockets are made there.";
    public const string BadPrefix = "Sandbox:Prefix must be 1-48 letters, digits, '-', '_' or '.', starting with a letter or digit.";
    public const string BadDisks = "Sandbox:WorkspaceDiskGb and Sandbox:LayerDiskGb must each be at least 1.";

    private static bool IsPrefix(string prefix)
    {
        try
        {
            MachinePrefix.Check(prefix);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string TooLong(int bytes) =>
        $"Sandbox:VmDirectory is too long: a machine's socket path would be {bytes} bytes, over {MaxSocketPathBytes}. Use a shorter folder.";

    public static IEnumerable<string> Problems(SandboxSettings s)
    {
        if (!IsPrefix(s.Prefix)) yield return BadPrefix;
        if (s.WorkspaceDiskGb < 1 || s.LayerDiskGb < 1) yield return BadDisks;
        if (!Path.IsPathFullyQualified(s.EgressDirectory) || !Path.IsPathFullyQualified(s.VmFolder))
        {
            yield return NotInEgress;
            yield break;
        }
        var egress = Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.EgressDirectory));
        var vm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.VmFolder));
        if (!vm.StartsWith(egress + "/", StringComparison.Ordinal)) yield return NotInEgress;
        // <vm>/k/<id16>/sock/v_3128: the longest socket the service or a VMM makes there.
        var bytes = Encoding.UTF8.GetByteCount(Path.Join(vm, "k", new string('0', 16), "sock", "v_" + MachineFolders.EgressPort));
        if (bytes > MaxSocketPathBytes) yield return TooLong(bytes);
    }
}
