using System.Runtime.InteropServices;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// What the doctor reads of a path's inode (statx, so the layout is the same on every architecture): its mode (file type and
/// permission bits), its owner and its group. Followed through a symlink.
/// </summary>
internal readonly partial record struct HostStat(uint Mode, uint Uid, uint Gid)
{
    private const uint TypeMask = 0xF000, SocketType = 0xC000;

    /// <summary>The permission bits (0700 is <c>0x1C0</c>).</summary>
    public uint Permissions => Mode & 0xFFF;

    public bool IsSocket => (Mode & TypeMask) == SocketType;

    /// <summary>The process's effective user id.</summary>
    public static uint EffectiveUid() => geteuid();

    /// <summary>The path's stat; null when it cannot be read (it is not there).</summary>
    public static unsafe HostStat? Of(string path)
    {
        const int AT_FDCWD = -100;
        const uint STATX_BASIC = 0x1 | 0x2 | 0x8 | 0x10; // type, mode, uid, gid
        var buffer = stackalloc byte[256];
        if (statx(AT_FDCWD, path, 0, STATX_BASIC, buffer) != 0) return null;
        // struct statx: u32 stx_mask, u32 stx_blksize, u64 stx_attributes, u32 stx_nlink, u32 stx_uid, u32 stx_gid, u16 stx_mode, ...
        if ((*(uint*)buffer & STATX_BASIC) != STATX_BASIC) return null;
        return new HostStat(*(ushort*)(buffer + 28), *(uint*)(buffer + 20), *(uint*)(buffer + 24));
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int statx(int dirfd, string path, int flags, uint mask, byte* buffer);

    [LibraryImport("libc")]
    private static partial uint geteuid();
}
