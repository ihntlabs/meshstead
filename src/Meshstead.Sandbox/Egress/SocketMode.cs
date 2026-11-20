using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meshstead.Sandbox;

/// <summary>
/// The mode of a socket the service has just bound, set without following a link. A socket folder can be writable from the machine's
/// side (a microVM's VMM has write access to its <c>sock/</c>), so between the bind and the mode change the socket can be swapped for a
/// link: <c>chmod(2)</c> by path would then change whatever the link names, as the service. The entry is opened itself (<c>O_PATH | O_NOFOLLOW</c>), must be a
/// socket, and its mode is set through that descriptor (<c>/proc/self/fd/&lt;fd&gt;</c>, as glibc's <c>fchmodat</c> does for
/// <c>AT_SYMLINK_NOFOLLOW</c>).
/// </summary>
internal static class SocketMode
{
    public static void Set(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The sandbox runs on Linux only.");
        var fd = Native.open(path, Native.OpenFlags);
        if (fd < 0) throw new IOException($"Could not open the socket {Path.GetFileName(path)} (errno {Marshal.GetLastPInvokeError()}).");
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (Native.TypeOf(handle) != Native.S_IFSOCK) throw new IOException($"{Path.GetFileName(path)} is not the socket the sandbox made.");
        File.SetUnixFileMode("/proc/self/fd/" + fd.ToString(CultureInfo.InvariantCulture), mode);
    }

    private static class Native
    {
        public const int S_IFMT = 0xF000, S_IFSOCK = 0xC000;
        private const int O_PATH = 0x200000, O_CLOEXEC = 0x80000, AT_EMPTY_PATH = 0x1000;
        private const uint STATX_TYPE = 1;

        /// <summary><c>O_PATH | O_NOFOLLOW | O_CLOEXEC</c>: <c>O_NOFOLLOW</c> differs between the architectures.</summary>
        public static int OpenFlags => O_PATH | O_CLOEXEC | RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 0x20000,
            Architecture.Arm64 => 0x8000,
            _ => throw new PlatformNotSupportedException("The sandbox runs on x86-64 and arm64 only."),
        };

        /// <summary>The file type of what <paramref name="file"/> is open on (a link, when it was one: it is not followed).</summary>
        public static int TypeOf(SafeFileHandle file)
        {
            var buffer = new byte[256];
            if (statx(file, "", AT_EMPTY_PATH, STATX_TYPE, buffer) != 0)
                throw new IOException($"Could not look at the socket (errno {Marshal.GetLastPInvokeError()}).");
            // struct statx: u32 stx_mask, u32 stx_blksize, u64 stx_attributes, u32 stx_nlink, u32 stx_uid, u32 stx_gid, u16 stx_mode
            return BitConverter.ToUInt16(buffer, 28) & S_IFMT;
        }

        [DllImport("libc", SetLastError = true)]
        public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int statx(SafeFileHandle dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] buffer);
    }
}
