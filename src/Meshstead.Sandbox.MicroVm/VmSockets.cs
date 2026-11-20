using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// A link where the service looked in a machine's socket folder: the folder itself, or an entry in it. Neither the service nor
/// cloud-hypervisor makes one (both make sockets only), so its VMM or its folder was compromised: the machine is quarantined.
/// </summary>
internal sealed class SockTamperedException(string what) : Exception($"The machine's socket folder {what}.");

/// <summary>
/// The service's own operations in a machine's <c>sock/</c> folder, all in one place. cloud-hypervisor's landlock gives a VMM write
/// access there (it makes its sockets in it), so an escaped VMM can plant entries in it, a symlink among them; none of these
/// operations follows one. The folder is opened once per use as a descriptor (<c>O_PATH | O_DIRECTORY | O_NOFOLLOW</c>), so a folder
/// that is a link is refused, and every name in it is then reached through that descriptor
/// (<c>/proc/self/fd/&lt;fd&gt;/&lt;name&gt;</c>, or a <c>*at</c> call), never through a path that could resolve elsewhere. Opening it checks
/// every entry: a link among them is <see cref="SockTamperedException"/>, which the backend treats as a takeover.
/// <para>
/// <c>connect(2)</c> takes no flag and follows a final symlink, so what it can still be raced into is the time between the check and
/// the connect: a VMM that swaps <c>v</c> for a link in that moment reaches whatever socket the link names with the service's
/// <c>CONNECT 600</c> and this boot's secret. That VMM has the secret already (its own disk), and every socket it could name it can
/// connect to itself, so the race gives it nothing it did not have.
/// </para>
/// </summary>
internal sealed partial class VmSockets : IDisposable
{
    private const string Agent = "v";

    private readonly SafeFileHandle _folder;
    private readonly string _path;

    private VmSockets(SafeFileHandle folder)
    {
        _folder = folder;
        _path = "/proc/self/fd/" + folder.DangerousGetHandle().ToInt32().ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The machine's socket folder, opened without following a link, with every entry in it checked. A folder that is a link, or that
    /// holds one, throws <see cref="SockTamperedException"/>; a folder that is not there throws <see cref="DirectoryNotFoundException"/>.
    /// </summary>
    public static VmSockets Open(MachineFolders folders)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("MicroVMs run on Linux only.");
        var fd = Native.open(folders.Sock, Native.OpenFolderFlags);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (new FileInfo(folders.Sock).LinkTarget is not null) throw new SockTamperedException("is a link");
            if (errno == Native.ENOENT) throw new DirectoryNotFoundException("The machine's socket folder is not there.");
            throw new IOException($"Could not open the machine's socket folder (errno {errno}).");
        }
        var sockets = new VmSockets(new SafeFileHandle(fd, ownsHandle: true));
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(sockets._path))
                if (new FileInfo(entry).LinkTarget is not null) throw new SockTamperedException($"holds a link named {Path.GetFileName(entry)}");
            return sockets;
        }
        catch
        {
            sockets.Dispose();
            throw;
        }
    }

    /// <summary>The path the service connects to for the guest's agent (the VMM's own vsock socket, <c>v</c>), through the folder's descriptor.</summary>
    public string AgentPath => _path + "/" + Agent;

    /// <summary>
    /// Removes what a VMM left as <c>v</c> before a new one makes its socket there: unlinked through the folder's descriptor, never
    /// followed (a link there is one <see cref="Open"/> has already refused, or one planted since, which goes as itself). A folder is
    /// refused, and nothing there is not an error.
    /// </summary>
    public void RemoveStale()
    {
        switch (Native.TypeOf(_folder, Agent))
        {
            case null: return;
            case Native.S_IFDIR: throw new IOException($"The machine's socket folder holds a folder named {Agent}.");
        }
        if (Native.unlinkat(_folder, Agent, 0) != 0 && Marshal.GetLastPInvokeError() is var errno && errno != Native.ENOENT)
            throw new IOException($"Could not remove the machine's stale socket (errno {errno}).");
    }

    public void Dispose() => _folder.Dispose();

    private static partial class Native
    {
        public const int ENOENT = 2;
        public const int S_IFMT = 0xF000, S_IFDIR = 0x4000;
        private const int O_PATH = 0x200000, O_CLOEXEC = 0x80000, AT_SYMLINK_NOFOLLOW = 0x100;
        private const uint STATX_TYPE = 1;

        /// <summary><c>O_PATH | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC</c>: the middle two differ between the architectures.</summary>
        public static int OpenFolderFlags => O_PATH | O_CLOEXEC | RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 0x10000 | 0x20000,
            Architecture.Arm64 => 0x4000 | 0x8000,
            _ => throw new PlatformNotSupportedException("MicroVMs run on x86-64 and arm64 only."),
        };

        /// <summary>The file type of <paramref name="name"/> in the folder, the entry itself (a link is not followed); null when it is not there.</summary>
        public static unsafe int? TypeOf(SafeFileHandle folder, string name)
        {
            var buffer = stackalloc byte[256];
            if (statx(folder, name, AT_SYMLINK_NOFOLLOW, STATX_TYPE, buffer) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                return errno == ENOENT ? null : throw new IOException($"Could not look at the machine's socket {name} (errno {errno}).");
            }
            // struct statx: u32 stx_mask, u32 stx_blksize, u64 stx_attributes, u32 stx_nlink, u32 stx_uid, u32 stx_gid, u16 stx_mode
            return *(ushort*)(buffer + 28) & S_IFMT;
        }

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        public static partial int open(string path, int flags);

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        public static partial int unlinkat(SafeFileHandle dirfd, string path, int flags);

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static unsafe partial int statx(SafeFileHandle dirfd, string path, int flags, uint mask, byte* buffer);
    }
}
