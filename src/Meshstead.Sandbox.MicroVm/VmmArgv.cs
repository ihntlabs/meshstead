using System.Globalization;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>The profile a guest boots with (<c>meshstead.profile=</c> on its kernel command line).</summary>
public enum GuestProfile { Person, Room, Scratch, Probe }

/// <summary>
/// The VM folder as the service sees it and as cloud-hypervisor does. Every path in the VMM's argv is the VMM's. Under the ruled
/// design (D3, option B) the VMM is a direct child of the service in the service's own container, so the two are the same folder;
/// the map keeps the two sides apart anyway, so a path built from the wrong side is caught (VmmArgvTests).
/// </summary>
public sealed record PathMap
{
    public PathMap(string serviceVmDirectory, string hostVmDirectory)
    {
        if (!Path.IsPathFullyQualified(serviceVmDirectory) || !Path.IsPathFullyQualified(hostVmDirectory))
            throw new ArgumentException("Both VM folders must be full paths.");
        ServiceVmDirectory = Path.TrimEndingDirectorySeparator(serviceVmDirectory);
        HostVmDirectory = Path.TrimEndingDirectorySeparator(hostVmDirectory);
    }

    public string ServiceVmDirectory { get; }
    public string HostVmDirectory { get; }

    /// <summary>The host path of a service path in the VM folder; a path outside it is refused.</summary>
    public string ToHost(string servicePath)
    {
        var relative = Path.GetRelativePath(ServiceVmDirectory, servicePath);
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new ArgumentException("The path is not in the VM folder.", nameof(servicePath));
        return relative == "." ? HostVmDirectory : Path.Combine(HostVmDirectory, relative);
    }
}

/// <summary>
/// One boot of one machine. <paramref name="Folders"/> are service paths (<see cref="PathMap"/> turns them into the VMM's).
/// <paramref name="Layer"/>: the machine's writable layer <c>layer.img</c> is the overlay upper of <c>/</c>; without it the upper is
/// a tmpfs. <paramref name="RuntimeMaxSeconds"/>: a bound on the D3-only unit, for the tests only (deleted with VmmUnit in T6).
/// </summary>
public sealed record VmmSpec(
    MachineFolders Folders,
    GuestProfile Profile,
    double Cpus,
    int MemoryMb,
    int PidsLimit,
    int TmpfsMb,
    bool Layer = true,
    int? RuntimeMaxSeconds = null)
{
    /// <summary>The tests' <c>test.img</c> as <c>/dev/vdd</c> and <c>meshstead.test=1</c> (needs the layer, so the disk is the fourth). Tests only.</summary>
    internal bool TestDisk { get; init; }
}

/// <summary>
/// The cloud-hypervisor argv of a machine (§3 of the microVM plan): exactly the root, the workspace, the layer, one vsock, a balloon
/// that only reports free pages, and virtio-rng. No network device, no API socket, no shared folder, and no serial or console but the
/// probe's serial. Seccomp on. Landlock on, which cloud-hypervisor scopes itself: "r" on the kernel and the rng source, "rw" on
/// EVERY disk path (the root image's too: <c>readonly=on</c> does not narrow it), "w" on the vsock socket's parent folder and "rw"
/// on the socket. So landlock does NOT protect the shared root image: the read-only mount of <see cref="MachineFolders.Shared"/>
/// does (T6). Every path is the VMM's (<see cref="PathMap"/>).
/// </summary>
public static class VmmArgv
{
    /// <summary>The guest's vsock CID (hybrid vsock is per VM, so every guest has the same one).</summary>
    public const int GuestCid = 3;

    /// <summary>The guest's PID 1, in the runtime image (<c>deploy/vm/guest-init</c>).</summary>
    public const string GuestInit = "/usr/local/libexec/meshstead/guest-init";

    /// <summary>Guest RAM outside the commands' cgroup, in MiB: the guest's kernel and its agent live in it (guest-init subtracts it).</summary>
    public const int GuestReserveMb = 128;

    /// <summary>The VMM's own memory beside the guest's RAM, in MiB, which admission reserves with each machine.</summary>
    public const int VmmOverheadMb = 256;

    public static IReadOnlyList<string> For(VmmSpec spec, PathMap paths)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(spec.MemoryMb, GuestReserveMb + 128);
        ArgumentOutOfRangeException.ThrowIfLessThan(spec.Cpus, 0.01);
        if (spec.TestDisk && !spec.Layer) throw new ArgumentException("A test disk needs the layer, so it is the fourth disk (/dev/vdd).");
        var m = spec.Folders;
        if (!string.Equals(m.VmDirectory, paths.ServiceVmDirectory, StringComparison.Ordinal))
            throw new ArgumentException("The machine's folders are not in the service's VM folder.");
        string H(string servicePath) => paths.ToHost(servicePath);

        List<string> disks =
        [
            $"path={H(MachineFolders.RootImage(m.VmDirectory))},readonly=on,direct=on,image_type=raw",
            $"path={H(m.WorkspaceImage)},direct=on,image_type=raw",
        ];
        if (spec.Layer) disks.Add($"path={H(m.LayerImage)},direct=on,image_type=raw");
        if (spec.TestDisk) disks.Add($"path={H(m.TestImage)},direct=on,image_type=raw");

        var probe = spec.Profile == GuestProfile.Probe;
        return
        [
            H(MachineFolders.Hypervisor(m.VmDirectory)),
            "--kernel", H(MachineFolders.Kernel(m.VmDirectory)),
            "--cmdline", KernelCommandLine(spec),
            "--cpus", "boot=" + ((int)Math.Ceiling(spec.Cpus)).ToString(CultureInfo.InvariantCulture),
            "--memory", "size=" + spec.MemoryMb.ToString(CultureInfo.InvariantCulture) + "M",
            "--balloon", "size=0,free_page_reporting=on",
            "--rng", "src=/dev/urandom",
            "--disk", .. disks,
            "--vsock", $"cid={GuestCid},socket={H(m.VsockSocket)}",
            "--seccomp", "true",
            "--landlock",
            // Nothing a guest prints reaches the host's journal: only the probe has a serial port, read for its marker alone.
            "--serial", probe ? "tty" : "off",
            "--console", "off",
        ];
    }

    /// <summary>
    /// The guest kernel's command line: the root and init, then only the profile and sizes (no key, no secret, no request text).
    /// </summary>
    public static string KernelCommandLine(VmmSpec spec)
    {
        var profile = spec.Profile.ToString().ToLowerInvariant();
        // panic=-1: a guest kernel that panics reboots at once instead of spinning a vCPU forever (what the VMM then does: T2).
        var line = "root=/dev/vda ro rootfstype=ext4 init=" + GuestInit + " quiet panic=-1"
            + (spec.Profile == GuestProfile.Probe ? " console=ttyS0" : "")
            + " meshstead.profile=" + profile
            + " meshstead.memory=" + spec.MemoryMb.ToString(CultureInfo.InvariantCulture)
            + " meshstead.pids=" + spec.PidsLimit.ToString(CultureInfo.InvariantCulture)
            + " meshstead.tmp=" + spec.TmpfsMb.ToString(CultureInfo.InvariantCulture);
        return spec.TestDisk ? line + " meshstead.test=1" : line;
    }
}
