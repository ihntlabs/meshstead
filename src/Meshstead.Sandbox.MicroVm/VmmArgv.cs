using System.Globalization;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>The profile a guest boots with (<c>meshstead.profile=</c> on its kernel command line).</summary>
public enum GuestProfile { Person, Room, Scratch, Probe }

/// <summary>
/// One boot of one machine. <paramref name="Folders"/> are the VM folder's paths, which the service and the VMM share: the VMM is a
/// direct child of the service in the service's own container (D3, option B), so one path means the same file to both.
/// <paramref name="Layer"/>: the machine's writable layer <c>layer.img</c> is the overlay upper of <c>/</c>; without it the upper is
/// a tmpfs.
/// </summary>
public sealed record VmmSpec(
    MachineFolders Folders,
    GuestProfile Profile,
    double Cpus,
    int MemoryMb,
    int PidsLimit,
    int TmpfsMb,
    bool Layer = true)
{
    /// <summary>The tests' <c>test.img</c> as <c>/dev/vdd</c> and <c>meshstead.test=1</c> (needs the layer, so the disk is the fourth). Tests only.</summary>
    internal bool TestDisk { get; init; }
}

/// <summary>
/// The cloud-hypervisor argv of a machine (§3 of the microVM plan): exactly the root, the workspace, the layer, the boot secret's
/// small read-only disk, one vsock, a balloon
/// that only reports free pages, and virtio-rng. No network device, no API socket, no shared folder, and no serial or console but the
/// probe's serial. Seccomp on. Landlock on, which cloud-hypervisor scopes itself: "r" on the kernel and the rng source, "rw" on
/// EVERY disk path (the root image's too: <c>readonly=on</c> does not narrow it), "w" on the vsock socket's parent folder and "rw"
/// on the socket. So landlock does NOT protect the shared root image: the read-only mount of <see cref="MachineFolders.Shared"/>
/// does (T6). The VMM's lifecycle events go to its stdout (<c>--event-monitor fd=1</c>), where <see cref="VmmProcess"/> watches
/// for a guest reboot. Every path is absolute and is the same for the service and the VMM.
/// </summary>
public static class VmmArgv
{
    /// <summary>The guest's vsock CID (hybrid vsock is per VM, so every guest has the same one).</summary>
    public const uint GuestCid = Meshstead.GuestProtocol.GuestPorts.GuestCid;

    /// <summary>The serial of the boot secret's disk (<see cref="MachineFolders.BootSecretImage"/>), by which guest-init finds it.</summary>
    public const string BootSecretSerial = "meshstead-boot";

    /// <summary>The guest's PID 1, in the runtime image (<c>deploy/vm/guest-init</c>).</summary>
    public const string GuestInit = "/usr/local/libexec/meshstead/guest-init";

    /// <summary>Guest RAM outside the commands' cgroup, in MiB: the guest's kernel and its agent live in it (guest-init subtracts it).</summary>
    public const int GuestReserveMb = 128;

    /// <summary>The VMM's own memory beside the guest's RAM, in MiB, which admission reserves with each machine.</summary>
    public const int VmmOverheadMb = 256;

    public static IReadOnlyList<string> For(VmmSpec spec)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(spec.MemoryMb, GuestReserveMb + 128);
        ArgumentOutOfRangeException.ThrowIfLessThan(spec.Cpus, 0.01);
        if (spec.TestDisk && !spec.Layer) throw new ArgumentException("A test disk needs the layer, so it is the fourth disk (/dev/vdd).");
        // A kept machine's guest mounts /dev/vdc as its layer; without one, the disk there would be the boot secret's.
        if (!spec.Layer && spec.Profile is GuestProfile.Person or GuestProfile.Room)
            throw new ArgumentException("A person's or a room's machine needs its layer (/dev/vdc).");
        var m = spec.Folders;

        List<string> disks =
        [
            $"path={MachineFolders.RootImage(m.VmDirectory)},readonly=on,direct=on,image_type=raw",
            $"path={m.WorkspaceImage},direct=on,image_type=raw",
        ];
        if (spec.Layer) disks.Add($"path={m.LayerImage},direct=on,image_type=raw");
        if (spec.TestDisk) disks.Add($"path={m.TestImage},direct=on,image_type=raw");
        // Last, so the others keep their names (vdb the workspace, vdc the layer, vdd the tests' disk); the guest finds it by serial.
        disks.Add($"path={m.BootSecretImage},readonly=on,image_type=raw,serial={BootSecretSerial}");

        var probe = spec.Profile == GuestProfile.Probe;
        return
        [
            MachineFolders.Hypervisor(m.VmDirectory),
            "--kernel", MachineFolders.Kernel(m.VmDirectory),
            "--cmdline", KernelCommandLine(spec),
            "--cpus", "boot=" + ((int)Math.Ceiling(spec.Cpus)).ToString(CultureInfo.InvariantCulture),
            "--memory", "size=" + spec.MemoryMb.ToString(CultureInfo.InvariantCulture) + "M",
            "--balloon", "size=0,free_page_reporting=on",
            "--rng", "src=/dev/urandom",
            "--disk", .. disks,
            "--vsock", $"cid={GuestCid},socket={m.VsockSocket}",
            "--seccomp", "true",
            "--landlock",
            // Lifecycle events (no guest text) on stdout, where the launcher sees a guest reboot and ends the VMM.
            "--event-monitor", "fd=1",
            // Nothing a guest prints reaches the host's journal: only the probe has a serial port, read for its marker alone. That
            // serial (tty) is the VMM's stdout, which is also the event stream VmmProcess watches: guest text in it for the probe
            // only (T8 must give the probe's serial a stream of its own before it reads it).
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
        // panic=-1: a guest kernel that panics reboots at once instead of spinning a vCPU forever; the reboot ends the VMM
        // (VmmProcess kills it at the reset).
        var line = "root=/dev/vda ro rootfstype=ext4 init=" + GuestInit + " quiet panic=-1"
            + (spec.Profile == GuestProfile.Probe ? " console=ttyS0" : "")
            + " meshstead.profile=" + profile
            + " meshstead.memory=" + spec.MemoryMb.ToString(CultureInfo.InvariantCulture)
            + " meshstead.pids=" + spec.PidsLimit.ToString(CultureInfo.InvariantCulture)
            + " meshstead.tmp=" + spec.TmpfsMb.ToString(CultureInfo.InvariantCulture);
        return spec.TestDisk ? line + " meshstead.test=1" : line;
    }
}
