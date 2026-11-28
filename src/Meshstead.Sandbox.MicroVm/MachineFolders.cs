using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Microsoft.Win32.SafeHandles;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// The layout of the VM folder (<c>Sandbox:VmDirectory</c>):
/// <list type="bullet">
/// <item><c>&lt;vm&gt;/shared/</c> (<see cref="Shared"/>): what every VM shares: <c>bin/cloud-hypervisor</c>, <c>bin/vmlinux</c>,
/// <c>bin/versions.env</c>, <c>root.img</c> and <c>root.json</c>. cloud-hypervisor's landlock grants "rw" on every <c>--disk</c>
/// path, the read-only root image included (<c>readonly=on</c> is the device's, not the file's), and the image belongs to the VMM's
/// own uid: neither stops an escaped VMM from rewriting the root every VM boots from. What stops it is a read-only mount of this
/// folder into the service's container (T6). Nothing a machine writes is ever in it.</item>
/// <item><c>&lt;vm&gt;/k/&lt;id16&gt;/</c>: one machine, read-write, in three folders split by who may write them:
/// <see cref="Disks"/> (the VMM's: <c>workspace.img</c>, <c>layer.img</c>), <see cref="Sock"/> (owned by the egress placement: the
/// VMM's hybrid vsock socket <c>v</c> and the egress listener <c>v_3128</c>) and <see cref="Host"/> (the service's only, never in the
/// VMM's scope: the stored key, the machine record, the undo points).</item>
/// </list>
/// cloud-hypervisor's landlock also grants it "w" on the vsock socket's parent folder, <see cref="Sock"/>: an escaped VMM can make,
/// rename and replace entries there, a symlink among them. Every operation the service makes in <see cref="Sock"/> therefore
/// refuses to follow a symlink (<see cref="VmSockets"/>), and a symlink found there quarantines the machine.
/// <para>Folders are named by <see cref="Id16"/>, a hash, so no key text is ever part of a path, a process name or an argv.</para>
/// </summary>
public sealed class MachineFolders
{
    /// <summary>The guest port of the egress listener (the forwarder in the guest connects to the host, CID 2, on it).</summary>
    public const int EgressPort = 3128;

    private MachineFolders(string vmDirectory, string id16)
    {
        VmDirectory = vmDirectory;
        Id16 = id16;
        Root = Path.Combine(vmDirectory, "k", id16);
    }

    public string VmDirectory { get; }
    public string Id16 { get; }
    /// <summary><c>&lt;vm&gt;/k/&lt;id16&gt;</c>.</summary>
    public string Root { get; }
    public string Disks => Path.Combine(Root, "disks");
    public string Sock => Path.Combine(Root, "sock");
    public string Host => Path.Combine(Root, "host");

    /// <summary>The workspace key this folder is for (<c>host/key</c>): compared on every open, since the folder's name is a hash.</summary>
    public string KeyFile => Path.Combine(Host, "key");
    /// <summary>The machine's record (<c>host/machine.json</c>, <see cref="MachineRecord"/>): there while the machine is, from its first boot.</summary>
    public string RecordFile => Path.Combine(Host, "machine.json");
    /// <summary>The workspace's undo points (<c>host/checkpoints/</c>): kept with the workspace, never with the machine.</summary>
    public string Checkpoints => Path.Combine(Host, "checkpoints");
    /// <summary>
    /// The key's quarantine (<c>host/compromised</c>): written when its guest agent was taken over or its socket folder held a link,
    /// and kept with the workspace. While it is there nothing is booted for the key; removing it lets the key start again, with a
    /// fresh layer.
    /// </summary>
    public string CompromisedFile => Path.Combine(Host, "compromised");

    public string WorkspaceImage => Path.Combine(Disks, "workspace.img");
    public string LayerImage => Path.Combine(Disks, "layer.img");
    /// <summary>
    /// The boot's secret as a disk (serial <c>meshstead-boot</c>, read-only): written by the launcher for one boot, 0600, in the
    /// service's own folder, opened by this machine's VMM only (landlock gives no other VMM this path), and removed once the guest
    /// has answered or the VMM has ended.
    /// </summary>
    public string BootSecretImage => Path.Combine(Host, "boot-secret");
    /// <summary>A test disk (<c>/dev/vdd</c> in a guest booted with <c>meshstead.test=1</c>); never made outside the tests.</summary>
    public string TestImage => Path.Combine(Disks, "test.img");
    /// <summary>cloud-hypervisor's hybrid vsock socket: the host connects here and writes <c>CONNECT &lt;port&gt;\n</c>.</summary>
    public string VsockSocket => Path.Combine(Sock, "v");
    /// <summary>Where cloud-hypervisor connects when the guest connects to (CID 2, <see cref="EgressPort"/>): <c>&lt;vsock&gt;_3128</c>.</summary>
    public string EgressSocket => GuestToHostSocket(EgressPort);

    /// <summary>The unix socket cloud-hypervisor connects to when the guest connects to the host (CID 2) on <paramref name="port"/>.</summary>
    public string GuestToHostSocket(int port) => VsockSocket + "_" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The machine folders of <paramref name="key"/> in the VM folder of the install whose prefix is <paramref name="prefix"/>.</summary>
    public static MachineFolders For(string vmDirectory, string prefix, string key)
    {
        if (!Path.IsPathFullyQualified(vmDirectory)) throw new ArgumentException("The VM folder must be a full path.", nameof(vmDirectory));
        return new MachineFolders(Path.TrimEndingDirectorySeparator(vmDirectory), Id16Of(prefix, key));
    }

    /// <summary>The folders of an existing machine folder named <paramref name="id16"/> (<see cref="IsId16"/>), in <paramref name="vmDirectory"/>.</summary>
    public static MachineFolders ForId(string vmDirectory, string id16)
    {
        if (!Path.IsPathFullyQualified(vmDirectory)) throw new ArgumentException("The VM folder must be a full path.", nameof(vmDirectory));
        if (!IsId16(id16)) throw new ArgumentException("Not a machine folder's name.", nameof(id16));
        return new MachineFolders(Path.TrimEndingDirectorySeparator(vmDirectory), id16);
    }

    /// <summary>Whether <paramref name="name"/> is a machine folder's name: 16 lower-case hex digits, nothing else.</summary>
    public static bool IsId16(string? name) =>
        name is { Length: 16 } && name.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>
    /// The first 16 hex digits of SHA-256 over the prefix, a NUL and the key: the name of a key's folder. The NUL keeps
    /// two different (prefix, key) pairs from hashing the same text.
    /// </summary>
    public static string Id16Of(string prefix, string key)
    {
        MachinePrefix.Check(prefix);
        if (!WorkspaceKey.IsValid(key)) throw new ArgumentException("Not a workspace key.", nameof(key));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(prefix + "\0" + key));
        return Convert.ToHexStringLower(hash)[..16];
    }

    /// <summary>Makes <see cref="Root"/> and its three folders, each 0700, when they are missing; an existing one is set back to 0700.</summary>
    public void Create()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("MicroVMs run on Linux only.");
        foreach (var folder in new[] { Path.Combine(VmDirectory, "k"), Root, Disks, Sock, Host })
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary><c>&lt;vm&gt;/shared</c>: the files every VM shares, to be mounted read-only into the service's container (T6).</summary>
    public static string Shared(string vmDirectory) => Path.Combine(vmDirectory, "shared");
    /// <summary>The VMM binary, as <c>deploy/vm/fetch.sh</c> puts it in the shared folder.</summary>
    public static string Hypervisor(string vmDirectory) => Path.Combine(Shared(vmDirectory), "bin", "cloud-hypervisor");
    /// <summary>The guest kernel, as <c>deploy/vm/fetch.sh</c> puts it in the shared folder.</summary>
    public static string Kernel(string vmDirectory) => Path.Combine(Shared(vmDirectory), "bin", "vmlinux");
    /// <summary>The root image every VM boots from, as <c>deploy/vm/build-root.sh</c> writes it in the shared folder.</summary>
    public static string RootImage(string vmDirectory) => Path.Combine(Shared(vmDirectory), "root.img");

    /// <summary>The program that makes a new ext4 image. Absolute: nothing the service runs resolves through PATH.</summary>
    public const string MkfsExt4 = "/usr/sbin/mkfs.ext4";

    /// <summary>The program that edits a new image before any guest has seen it (its one edit: no <c>lost+found</c>).</summary>
    public const string Debugfs = "/usr/sbin/debugfs";

    /// <summary>
    /// Makes a new sparse ext4 image of <paramref name="gb"/> GiB at <paramref name="path"/>, whose root folder belongs to
    /// <paramref name="ownerUid"/> (and the group of the same number). Written as <c>&lt;path&gt;.partial</c>, 0600, then renamed, so a
    /// half-made image never has the final name; an existing image is never replaced. The storage is a new sparse file, so it is
    /// zeroed: mkfs neither writes the inode tables nor leaves them for the guest kernel to zero (which would allocate them). Its root
    /// folder holds nothing (no <c>lost+found</c>). The folder is fsynced after the rename. It relies on the caller holding the key's lock: two calls for one path at once are not safe.
    /// </summary>
    public static async Task CreateSparseExt4(string path, int gb, int ownerUid = 0, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("MicroVMs run on Linux only.");
        ArgumentOutOfRangeException.ThrowIfLessThan(gb, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(ownerUid);
        if (File.Exists(path)) throw new IOException($"{Path.GetFileName(path)} already exists.");
        var partial = path + ".partial";
        File.Delete(partial);
        try
        {
            await using (var file = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
                file.SetLength((long)gb << 30);

            var owner = ownerUid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var run = await HostCommand.RunAsync(MkfsExt4,
                ["-q", "-F", "-m", "0", "-E", $"root_owner={owner}:{owner},assume_storage_prezeroed=1", "--", partial],
                TimeSpan.FromSeconds(60), ct);
            if (run.ExitCode != 0)
            {
                File.Delete(partial);
                throw new IOException($"mkfs.ext4 failed ({run.ExitCode}): {run.Stderr.Trim()}");
            }
            // No lost+found: mkfs makes it root's and 0700 at the root of the file system, so the workspace's agent could not read its own
            // workspace whole (a usage walk, a manifest, a zip), and a container's workspace has none. e2fsck makes one when it needs it.
            // The image is the host's own and no guest has had it, so the host may edit it (and read it to check).
            await HostCommand.RunAsync(Debugfs, ["-w", "-R", "rmdir lost+found", "--", partial], TimeSpan.FromSeconds(30), ct);
            var listing = await HostCommand.RunAsync(Debugfs, ["-R", "ls -p /", "--", partial], TimeSpan.FromSeconds(30), ct);
            if (listing.ExitCode != 0 || listing.Stdout.Contains("/lost+found/", StringComparison.Ordinal))
            {
                File.Delete(partial);
                throw new IOException("The new image's lost+found could not be removed.");
            }
            File.Move(partial, path, overwrite: false);
        }
        catch
        {
            // Whatever ended the make (a cancellation or a time-out included), no half-made image is left: beside a key's workspace one
            // would read as a copy cut short (VmWorkspaceStore.HasWorkspaceState).
            try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        FsyncFolder(Path.GetDirectoryName(path)!);
    }

    /// <summary>Makes a folder's entries (a rename into it) durable.</summary>
    internal static void FsyncFolder(string folder)
    {
        var fd = Native.open(folder, 0); // O_RDONLY: a folder opens read-only on every Linux architecture
        if (fd < 0) throw new IOException($"Could not open {folder} to sync it (errno {Marshal.GetLastPInvokeError()}).");
        try
        {
            if (Native.fsync(fd) != 0) throw new IOException($"Could not sync {folder} (errno {Marshal.GetLastPInvokeError()}).");
        }
        finally
        {
            _ = Native.close(fd);
        }
    }

    /// <summary>
    /// Makes a file's contents durable without writing to it. Not <see cref="FileStream.Flush(bool)"/>: on a stream that cannot write, that
    /// issues no <c>fsync</c> at all, and it drops a refusal (EINVAL).
    /// </summary>
    internal static void FsyncFile(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (Native.fsync(file) != 0) throw new IOException($"Could not sync {path} (errno {Marshal.GetLastPInvokeError()}).");
    }

    /// <summary><c>rename(2)</c>: atomic, and an error (never a copy) when the two paths are on different file systems.</summary>
    internal static void RenameSameFileSystem(string from, string to)
    {
        if (Native.rename(from, to) != 0) throw new IOException($"Could not rename {from} (errno {Marshal.GetLastPInvokeError()}).");
    }

    private static class Native
    {
        [DllImport("libc", SetLastError = true)] public static extern int rename([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);
        [DllImport("libc", SetLastError = true)] public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
        [DllImport("libc", SetLastError = true)] public static extern int fsync(int fd);
        [DllImport("libc", SetLastError = true)] public static extern int fsync(SafeFileHandle fd);
        [DllImport("libc", SetLastError = true)] public static extern int close(int fd);
    }
}
