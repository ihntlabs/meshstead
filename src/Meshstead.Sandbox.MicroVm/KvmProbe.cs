using System.Globalization;
using System.Runtime.InteropServices;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// Whether this process can run microVMs, as the doctor's checks 2 and 3 have it (the plan's section 6), run by the backend when the service
/// starts so that no machine is ever tried on a host that cannot run one: the group that owns <c>/dev/kvm</c> is one of this
/// process's groups and is the one the service was given (<c>Sandbox:KvmGid</c>), and <c>/dev/kvm</c> opens read-write and answers
/// <c>KVM_GET_API_VERSION</c> with 12. Each failure is its check's sentence, which names the fix.
/// </summary>
public static partial class KvmProbe
{
    public const string Device = "/dev/kvm";
    public const string Unusable = "The sandbox can't use /dev/kvm. Run deploy/vm/setup.sh, which gives the sandbox service /dev/kvm and the kvm group.";

    public static string WrongGroup(long gid) =>
        $"/dev/kvm belongs to group {gid.ToString(CultureInfo.InvariantCulture)}, which the sandbox service was not given. Run deploy/vm/setup.sh again.";

    /// <summary>Null when this process can run microVMs; otherwise the first failing check's sentence.</summary>
    public static string? Check(int kvmGid, string device = Device)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(device)) return Unusable;
        if (Native.stat_gid(device) is not { } owner) return Unusable;
        if (owner == 0 || owner != kvmGid || !OwnGroups().Contains(owner)) return WrongGroup(owner);
        try
        {
            using var kvm = new FileStream(device, FileMode.Open, FileAccess.ReadWrite);
            var version = Native.ioctl((int)kvm.SafeFileHandle.DangerousGetHandle(), Native.KVM_GET_API_VERSION, 0);
            return version == 12 ? null : Unusable;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return Unusable;
        }
    }

    /// <summary>This process's effective group and its supplementary groups.</summary>
    internal static HashSet<long> OwnGroups()
    {
        var groups = new HashSet<long> { Native.getegid() };
        var n = Native.getgroups(0, null);
        if (n <= 0) return groups;
        var list = new uint[n];
        n = Native.getgroups(n, list);
        for (var i = 0; i < n; i++) groups.Add(list[i]);
        return groups;
    }

    private static partial class Native
    {
        public const nuint KVM_GET_API_VERSION = 0xAE00;
        [LibraryImport("libc", SetLastError = true)] public static partial int ioctl(int fd, nuint request, nint arg);
        [LibraryImport("libc")] public static partial uint getegid();
        [LibraryImport("libc", SetLastError = true)] public static partial int getgroups(int size, [Out] uint[]? list);

        /// <summary>The owning group of <paramref name="path"/> (statx, so the layout is the same on every architecture); null when it cannot be read.</summary>
        public static unsafe long? stat_gid(string path)
        {
            const int AT_FDCWD = -100, STATX_GID = 0x10;
            var buffer = stackalloc byte[256];
            if (statx(AT_FDCWD, path, 0, STATX_GID, buffer) != 0) return null;
            // struct statx: u32 stx_mask, u32 stx_blksize, u64 stx_attributes, u32 stx_nlink, u32 stx_uid, u32 stx_gid, ...
            if ((*(uint*)buffer & STATX_GID) == 0) return null;
            return *(uint*)(buffer + 24);
        }

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static unsafe partial int statx(int dirfd, string path, int flags, uint mask, byte* buffer);
    }
}
