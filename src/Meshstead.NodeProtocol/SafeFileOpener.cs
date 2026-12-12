using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meshstead.NodeProtocol;

/// <summary>
/// Opens local files with symlink-following disabled on the final path component (<c>O_NOFOLLOW</c> on Unix)
/// to defend against TOCTOU symlink swaps between policy canonicalization and open.
/// </summary>
public static partial class SafeFileOpener
{
    private const int UnixMode0600 = 0x180; // 0600
    private const int UnixMode0644 = 0x1A4; // 0644

    /// <summary>Opens an existing regular file for reading without following a symlink at the final component.</summary>
    public static FileStream OpenReadNoFollow(string canonicalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalPath);

        if (OperatingSystem.IsWindows())
        {
            VerifyNotSymlinkOnWindows(canonicalPath);
            return new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        var flags = UnixReadOnlyFlags();
        var fd = UnixOpen(canonicalPath, flags, 0);
        if (fd < 0)
            ThrowErrno(canonicalPath, Marshal.GetLastPInvokeError());

        var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
        try
        {
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens or creates a file for writing without following a symlink at the final component (<c>O_NOFOLLOW</c>).
    /// Truncates existing regular files when <paramref name="truncate"/> is true.
    /// </summary>
    public static FileStream OpenWriteNoFollow(string canonicalPath, bool truncate = true, bool ownerOnlyPermissions = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalPath);

        if (OperatingSystem.IsWindows())
        {
            if (File.Exists(canonicalPath))
                VerifyNotSymlinkOnWindows(canonicalPath);
            return new FileStream(
                canonicalPath,
                truncate ? FileMode.Create : FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.None);
        }

        var flags = UnixWriteFlags(truncate);
        var mode = ownerOnlyPermissions ? UnixMode0600 : UnixMode0644;
        var fd = UnixOpen(canonicalPath, flags, mode);
        if (fd < 0)
            ThrowErrno(canonicalPath, Marshal.GetLastPInvokeError());

        var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
        try
        {
            return new FileStream(handle, FileAccess.Write);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void VerifyNotSymlinkOnWindows(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException($"Refusing to follow symbolic link or reparse point: {path}");
    }

    private static int UnixReadOnlyFlags()
    {
        if (OperatingSystem.IsMacOS())
            return 0x0000 | 0x0100 | 0x1000000; // O_RDONLY | O_NOFOLLOW | O_CLOEXEC

        var noFollow = RuntimeInformation.OSArchitecture is Architecture.Arm64 or Architecture.Arm
            ? 0x8000    // Linux asm-generic arm64/arm: O_NOFOLLOW = 0100000
            : 0x20000;  // Linux x86_64: O_NOFOLLOW = 0400000
        return 0x0000 | noFollow | 0x80000; // O_RDONLY | O_NOFOLLOW | O_CLOEXEC
    }

    private static int UnixWriteFlags(bool truncate)
    {
        if (OperatingSystem.IsMacOS())
        {
            // O_WRONLY (1) | O_CREAT (0x0200) | O_NOFOLLOW (0x0100) | O_CLOEXEC (0x1000000) | optional O_TRUNC (0x0400)
            return 0x0001 | 0x0200 | 0x0100 | 0x1000000 | (truncate ? 0x0400 : 0);
        }

        var noFollow = RuntimeInformation.OSArchitecture is Architecture.Arm64 or Architecture.Arm
            ? 0x8000    // Linux arm64/arm
            : 0x20000;  // Linux x86_64
        // O_WRONLY (1) | O_CREAT (0x40) | O_CLOEXEC (0x80000) | optional O_TRUNC (0x200)
        return 0x0001 | 0x0040 | noFollow | 0x80000 | (truncate ? 0x0200 : 0);
    }

    private static void ThrowErrno(string path, int errno)
    {
        // ELOOP: 40 on Linux, 62 on macOS
        var isEloop = OperatingSystem.IsMacOS() ? errno == 62 : errno == 40;
        if (isEloop)
            throw new UnauthorizedAccessException($"Refusing to follow symbolic link (ELOOP): {path}");

        // ENOENT: 2 on Linux and macOS
        if (errno == 2)
            throw new FileNotFoundException($"File not found: {path}", path);

        // EACCES (13) / EPERM (1)
        if (errno is 13 or 1)
            throw new UnauthorizedAccessException($"Permission denied opening {path} (errno {errno}).");

        // EISDIR: 21 on Linux and macOS
        if (errno == 21)
            throw new IOException($"Path is a directory: {path}");

        throw new IOException($"Could not open {path} (errno {errno}).");
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnixOpen(string pathname, int flags, int mode);
}
