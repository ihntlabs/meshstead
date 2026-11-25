using System.Runtime.InteropServices;
using System.Text;
using Meshstead.GuestProtocol;

namespace Meshstead.GuestAgent;

/// <summary>
/// Keeps the egress forwarder running: started by the agent as <see cref="GuestUsers.Forwarder"/> in <c>infra</c>
/// (<see cref="Heads.Forwarder"/>), and started again a second after it ends, for as long as the agent runs. The agent's commands
/// (10001) can neither signal it nor take its port.
/// <para>
/// The port is the agent's: it binds <c>127.0.0.1:3128</c> once, before it listens for the host (so before any command of the
/// guest can run), and keeps that listener for its life. Every start of the forwarder is handed the listener as its descriptor
/// <see cref="ListenerFd"/> (<c>MESHSTEAD_EGRESS_LISTEN_FD</c>) and never binds the port itself, so between one forwarder's end and
/// the next one's start the port stays taken: a command cannot bind it, whatever options it binds with (the listener has no
/// <c>SO_REUSEPORT</c>, and Linux shares a port only between sockets of one user that all have it). Connections made meanwhile
/// wait in the listener's backlog for the next forwarder.
/// </para>
/// <para>
/// The network socket's file (<see cref="SocketPath"/>) is the agent's in the same way: bound once, before any command can run, in a folder
/// only root may write, and handed to every start of the forwarder as its descriptor <see cref="SocketFd"/>
/// (<c>MESHSTEAD_EGRESS_SOCKET_FD</c>). The forwarder relays its clients as it does the port's.
/// </para>
/// <para>
/// The forwarder relays to the host over vsock (<c>MESHSTEAD_EGRESS_VSOCK=2:3128</c>), where cloud-hypervisor connects to the
/// sandbox service's socket for this machine. Its environment is exactly <see cref="Environment"/>; its stdin, stdout and stderr
/// are the agent's (nowhere: guest-init points them at /dev/null); every other descriptor of the agent's is close-on-exec. It is spawned
/// with <c>posix_spawn</c>, which hands the listeners on by a <c>dup2</c> each in the child only: the agent's own descriptors stay
/// close-on-exec, so no command the agent starts ever inherits one.
/// </para>
/// </summary>
internal static class Forwarder
{
    public static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(1);

    /// <summary>The descriptor the forwarder finds its listener on.</summary>
    public const int ListenerFd = 3;

    /// <summary>The descriptor the forwarder finds the socket file's listener on.</summary>
    public const int SocketFd = 4;

    /// <summary>The workspace's network socket as a file, where a container has it too: what a client that is told of a socket speaks to.</summary>
    public const string SocketPath = "/run/meshstead/egress.sock";

    /// <summary>Where the forwarder listens (on 127.0.0.1): the port every proxy variable and setting of the image names.</summary>
    public const ushort Port = 3128;

    /// <summary>
    /// The forwarder's whole environment. <c>LC_ALL=C</c> keeps Python on the C locale, which glibc has built in: without it Python
    /// moves to C.UTF-8, and glibc then reads that locale's files and the gconv cache by absolute paths, which name the machine's
    /// writable root (measured: <c>/usr/lib/locale/C.utf8/LC_CTYPE</c> and <c>gconv-modules.cache</c> were mapped). The forwarder
    /// reads and writes bytes only.
    /// </summary>
    public static IReadOnlyList<string> Environment { get; } =
    [
        "MESHSTEAD_EGRESS_LISTEN_FD=" + ListenerFd.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "MESHSTEAD_EGRESS_SOCKET_FD=" + SocketFd.ToString(System.Globalization.CultureInfo.InvariantCulture),
        $"MESHSTEAD_EGRESS_VSOCK={GuestPorts.HostCid}:{GuestPorts.Egress}",
        "LC_ALL=C",
    ];

    /// <summary>
    /// Binds the port and the socket file (at once, before the caller goes on) and starts the supervisor. One that cannot be bound ends the agent
    /// (the exception), and guest-init then powers the guest off: nothing in the guest has run yet that could hold the port, so a bind
    /// that fails is not a race to retry later, when commands run and one of them could have taken the port. A guest with no forwarder
    /// listening is a guest with no network, never one where a command answers the proxy's clients.
    /// </summary>
    public static void Start(Heads heads, ushort port = Port, string socketPath = SocketPath)
    {
        var listener = Listen(port);
        int socket;
        try
        {
            socket = ListenUnix(socketPath);
        }
        catch
        {
            _ = Native.close(listener);
            throw;
        }
        new Thread(() => Supervise(heads.Forwarder(), listener, socket)) { IsBackground = true, Name = "forwarder" }.Start();
    }

    private static void Supervise(IReadOnlyList<string> argv, int listener, int socket)
    {
        while (true)
        {
            if (Spawn(argv, Environment, listener, socket) is var pid and > 0) Wait(pid);
            Thread.Sleep(RestartDelay);
        }
    }

    /// <summary>
    /// A listening TCP socket on <c>127.0.0.1:<paramref name="port"/></c>, close-on-exec and never descriptor <see cref="ListenerFd"/>.
    /// Throws when it cannot be made or bound (the port is taken).
    /// </summary>
    internal static int Listen(ushort port)
    {
        var fd = Native.socket(Native.AF_INET, Native.SOCK_STREAM | Native.SOCK_CLOEXEC, 0);
        if (fd < 0) throw Native.Error("socket(AF_INET)");
        var address = new Native.SockaddrIn
        {
            Family = Native.AF_INET,
            Port = (ushort)System.Net.IPAddress.HostToNetworkOrder((short)port),
            Address = (uint)System.Net.IPAddress.HostToNetworkOrder(0x7F000001),
        };
        if (Native.bind_in(fd, ref address, Native.SockaddrInSize) != 0 || Native.listen(fd, 128) != 0)
        {
            var failure = Native.Error($"binding 127.0.0.1:{port}");
            _ = Native.close(fd);
            throw failure;
        }
        return OffTarget(fd, ListenerFd, SocketFd);
    }

    /// <summary>
    /// A listening Unix stream socket at <paramref name="path"/> that anyone may connect to (0666), close-on-exec and on neither of the
    /// forwarder's descriptors. Throws when it cannot be made or bound: a path that is taken is never removed, and nothing in the guest has
    /// run yet that could have made it.
    /// </summary>
    internal static unsafe int ListenUnix(string path)
    {
        var name = Encoding.UTF8.GetBytes(path);
        var address = new Native.SockaddrUn { Family = Native.AF_UNIX };
        // The last byte is the string's end: a longer path is refused, never cut short.
        if (name.Length is 0 or >= Native.SockaddrUnPath) throw new IOException($"{path} is no socket path.");
        for (var i = 0; i < name.Length; i++) address.Path[i] = name[i];
        var fd = Native.socket(Native.AF_UNIX, Native.SOCK_STREAM | Native.SOCK_CLOEXEC, 0);
        if (fd < 0) throw Native.Error("socket(AF_UNIX)");
        try
        {
            if (Native.bind_un(fd, ref address, sizeof(Native.SockaddrUn)) != 0) throw Native.Error($"binding {path}");
            // The mode before the listen: no client can be refused by the umask's.
            if (Native.chmod(path, 0b110_110_110) != 0) throw Native.Error($"setting the mode of {path}");
            if (Native.listen(fd, 128) != 0) throw Native.Error($"listening on {path}");
        }
        catch
        {
            _ = Native.close(fd);
            throw;
        }
        return OffTarget(fd, ListenerFd, SocketFd);
    }

    /// <summary>
    /// <paramref name="fd"/> itself, or, when it is one of <paramref name="targets"/>, a close-on-exec copy above them all (the original
    /// closed): a <c>dup2</c> of a descriptor onto itself would leave it as it is, one <c>dup2</c> would take the other's source, and a
    /// listener must not stay on a forwarder's number in the agent. At the agent's boot the first descriptor made is descriptor 3, so this
    /// move is the path production takes.
    /// </summary>
    internal static int OffTarget(int fd, params int[] targets)
    {
        if (!targets.Contains(fd)) return fd;
        var moved = Native.fcntl(fd, Native.F_DUPFD_CLOEXEC, targets.Max() + 1);
        var failure = moved < 0 ? Native.Error("fcntl(F_DUPFD_CLOEXEC)") : null;
        _ = Native.close(fd);
        return failure is null ? moved : throw failure;
    }

    /// <summary>
    /// Starts <paramref name="argv"/> (its head an absolute path) with exactly <paramref name="env"/>, in <c>/</c>, every signal at its
    /// default and none blocked, <paramref name="listener"/> as its descriptor <see cref="ListenerFd"/> and <paramref name="socket"/> as its
    /// descriptor <see cref="SocketFd"/>; its pid, or -1 when it did not start.
    /// </summary>
    internal static unsafe int Spawn(IReadOnlyList<string> argv, IReadOnlyList<string> env, int listener, int socket)
    {
        var owned = new List<nint>();
        // glibc's opaque structures, 8-byte aligned and larger than glibc's own (80, 336 and 128 bytes on x86_64 and arm64).
        var actions = stackalloc long[32];
        var attributes = stackalloc long[64];
        var signals = stackalloc long[16];
        try
        {
            var path = Utf8(argv[0], owned);
            var args = Vector(argv, owned);
            var vars = Vector(env, owned);
            var root = Utf8("/", owned);
            if (Native.posix_spawn_file_actions_init(actions) != 0) return -1;
            try
            {
                if (Native.posix_spawnattr_init(attributes) != 0) return -1;
                try
                {
                    if (Native.posix_spawn_file_actions_adddup2(actions, listener, ListenerFd) != 0
                        || Native.posix_spawn_file_actions_adddup2(actions, socket, SocketFd) != 0
                        || Native.posix_spawn_file_actions_addchdir_np(actions, root) != 0
                        || Native.sigfillset(signals) != 0
                        || Native.posix_spawnattr_setsigdefault(attributes, signals) != 0
                        || Native.sigemptyset(signals) != 0
                        || Native.posix_spawnattr_setsigmask(attributes, signals) != 0
                        || Native.posix_spawnattr_setflags(attributes, Native.POSIX_SPAWN_SETSIGDEF | Native.POSIX_SPAWN_SETSIGMASK) != 0)
                        return -1;
                    int pid;
                    return Native.posix_spawn(&pid, path, actions, attributes, args, vars) == 0 ? pid : -1;
                }
                finally
                {
                    _ = Native.posix_spawnattr_destroy(attributes);
                }
            }
            finally
            {
                _ = Native.posix_spawn_file_actions_destroy(actions);
            }
        }
        finally
        {
            foreach (var p in owned) Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>Waits for the child to end, and reaps it.</summary>
    internal static unsafe void Wait(int pid)
    {
        int status;
        while (Native.waitpid(pid, &status, 0) < 0 && Marshal.GetLastPInvokeError() == Native.EINTR)
        {
        }
    }

    private static unsafe byte* Utf8(string text, List<nint> owned)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var p = Marshal.AllocHGlobal(bytes.Length + 1);
        owned.Add(p);
        Marshal.Copy(bytes, 0, p, bytes.Length);
        ((byte*)p)[bytes.Length] = 0;
        return (byte*)p;
    }

    /// <summary>A NULL-terminated array of C strings.</summary>
    private static unsafe byte** Vector(IReadOnlyList<string> items, List<nint> owned)
    {
        var p = Marshal.AllocHGlobal((items.Count + 1) * sizeof(nint));
        owned.Add(p);
        var vector = (byte**)p;
        for (var i = 0; i < items.Count; i++) vector[i] = Utf8(items[i], owned);
        vector[items.Count] = null;
        return vector;
    }
}

internal static unsafe partial class Native
{
    public const int AF_INET = 2;
    public const int SockaddrInSize = 16;
    public const int AF_UNIX = 1;
    public const int SockaddrUnPath = 108;
    public const int F_DUPFD_CLOEXEC = 1030;
    public const short POSIX_SPAWN_SETSIGDEF = 0x04;
    public const short POSIX_SPAWN_SETSIGMASK = 0x08;

    /// <summary><c>struct sockaddr_in</c> (netinet/in.h): 16 bytes, its port and address in network order.</summary>
    [StructLayout(LayoutKind.Sequential, Size = SockaddrInSize)]
    public struct SockaddrIn
    {
        public ushort Family;
        public ushort Port;
        public uint Address;
        public ulong Zero;
    }

    /// <summary><c>struct sockaddr_un</c> (sys/un.h): the family and a zero-ended path.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SockaddrUn
    {
        public ushort Family;
        public fixed byte Path[SockaddrUnPath];
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] public static partial int chmod(string path, uint mode);
    [LibraryImport("libc", EntryPoint = "bind", SetLastError = true)] public static partial int bind_un(int fd, ref SockaddrUn address, int length);
    [LibraryImport("libc", EntryPoint = "bind", SetLastError = true)] public static partial int bind_in(int fd, ref SockaddrIn address, int length);
    [LibraryImport("libc", SetLastError = true)] public static partial int close(int fd);
    [LibraryImport("libc", SetLastError = true)] public static partial int fcntl(int fd, int command, int argument);
    [LibraryImport("libc", SetLastError = true)] public static partial int waitpid(int pid, int* status, int options);
    // The posix_spawn family returns its error; it does not set errno.
    [LibraryImport("libc")] public static partial int posix_spawn(int* pid, byte* path, void* actions, void* attributes, byte** argv, byte** envp);
    [LibraryImport("libc")] public static partial int posix_spawn_file_actions_init(void* actions);
    [LibraryImport("libc")] public static partial int posix_spawn_file_actions_destroy(void* actions);
    [LibraryImport("libc")] public static partial int posix_spawn_file_actions_adddup2(void* actions, int fd, int target);
    [LibraryImport("libc")] public static partial int posix_spawn_file_actions_addchdir_np(void* actions, byte* path);
    [LibraryImport("libc")] public static partial int posix_spawnattr_init(void* attributes);
    [LibraryImport("libc")] public static partial int posix_spawnattr_destroy(void* attributes);
    [LibraryImport("libc")] public static partial int posix_spawnattr_setflags(void* attributes, short flags);
    [LibraryImport("libc")] public static partial int posix_spawnattr_setsigdefault(void* attributes, void* signals);
    [LibraryImport("libc")] public static partial int posix_spawnattr_setsigmask(void* attributes, void* signals);
    [LibraryImport("libc")] public static partial int sigfillset(void* signals);
    [LibraryImport("libc")] public static partial int sigemptyset(void* signals);
}
