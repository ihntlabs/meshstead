using System.Runtime.InteropServices;
using Meshstead.GuestProtocol;
using Microsoft.Win32.SafeHandles;

namespace Meshstead.GuestAgent;

/// <summary>Which vsock peers the agent talks to: only the host (CID 2). Every other connection is closed unread.</summary>
public static class AcceptFilter
{
    /// <summary>
    /// True only for the host. A guest process that connects to the agent over vsock loopback has the local CID (1) or the guest's
    /// own (3) as its peer, never 2: the kernel sets the peer CID, not the peer.
    /// </summary>
    public static bool Allows(uint peerCid) => peerCid == GuestPorts.HostCid;
}

/// <summary>
/// A vsock (<c>AF_VSOCK</c>, family 40) stream listener, through libc: .NET's <c>Socket</c> does not know the family. Accepted
/// connections are <see cref="FdStream"/>s, and each comes with its peer's CID as the kernel reports it.
/// </summary>
internal sealed class VsockListener : IDisposable
{
    private const uint AnyCid = 0xFFFFFFFF; // VMADDR_CID_ANY
    private readonly SafeFileHandle _fd;

    private VsockListener(SafeFileHandle fd) => _fd = fd;

    public static VsockListener Listen(uint port, int backlog = 64)
    {
        var fd = Native.socket(Native.AF_VSOCK, Native.SOCK_STREAM | Native.SOCK_CLOEXEC, 0);
        if (fd < 0) throw Native.Error("socket(AF_VSOCK)");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        var address = new Native.SockaddrVm { Family = Native.AF_VSOCK, Port = port, Cid = AnyCid };
        if (Native.bind(fd, ref address, Native.SockaddrVmSize) != 0 || Native.listen(fd, backlog) != 0)
        {
            var error = Native.Error($"bind/listen on vsock port {port}");
            handle.Dispose();
            throw error;
        }
        return new VsockListener(handle);
    }

    /// <summary>Blocks until a connection arrives; returns it and its peer's CID.</summary>
    public (FdStream Stream, uint PeerCid) Accept()
    {
        var (fd, cid) = AcceptLoop(() =>
        {
            var address = new Native.SockaddrVm();
            var length = Native.SockaddrVmSize;
            var accepted = Native.accept4((int)_fd.DangerousGetHandle(), ref address, ref length, Native.SOCK_CLOEXEC);
            return (accepted, address.Cid, accepted >= 0 ? 0 : Marshal.GetLastPInvokeError());
        }, Thread.Sleep);
        return (new FdStream(new SafeFileHandle(fd, ownsHandle: true)), cid);
    }

    /// <summary>The wait after an accept that failed for want of a resource (descriptors, buffers, memory).</summary>
    public static readonly TimeSpan ResourceBackoff = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Calls <paramref name="accept"/> until it returns a connection. An interrupted or aborted accept is tried again at once; one
    /// that failed for want of a resource (EMFILE, ENFILE, ENOBUFS, ENOMEM) is tried again after <see cref="ResourceBackoff"/>, so
    /// a flood of connections never ends the agent; any other error throws.
    /// </summary>
    internal static (int Fd, uint Cid) AcceptLoop(Func<(int Fd, uint Cid, int Errno)> accept, Action<TimeSpan> wait)
    {
        while (true)
        {
            var (fd, cid, errno) = accept();
            if (fd >= 0) return (fd, cid);
            if (errno is Native.EINTR or Native.ECONNABORTED) continue;
            if (errno is Native.EMFILE or Native.ENFILE or Native.ENOBUFS or Native.ENOMEM)
            {
                wait(ResourceBackoff);
                continue;
            }
            throw new IOException($"accept4 on vsock failed (errno {errno}).");
        }
    }

    public void Dispose() => _fd.Dispose();
}

/// <summary>
/// A stream over a connected socket's file descriptor, with blocking reads and writes through libc (a read and a write may run
/// at once, on two threads). Async calls run the blocking call on the thread pool; cancelling one shuts the socket down, which
/// ends the call. Every call holds a reference on the handle, so the descriptor is closed only after the last call returned.
/// </summary>
internal sealed class FdStream(SafeFileHandle fd) : Stream
{
    private int _shut;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override unsafe int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        var added = false;
        fd.DangerousAddRef(ref added);
        try
        {
            fixed (byte* p = buffer)
                while (true)
                {
                    var n = Native.read((int)fd.DangerousGetHandle(), p, buffer.Length);
                    if (n >= 0) return (int)n;
                    if (Marshal.GetLastPInvokeError() == Native.EINTR) continue;
                    if (Volatile.Read(ref _shut) != 0) return 0;
                    throw Native.Error("read");
                }
        }
        finally
        {
            if (added) fd.DangerousRelease();
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override unsafe void Write(ReadOnlySpan<byte> buffer)
    {
        var added = false;
        fd.DangerousAddRef(ref added);
        try
        {
            fixed (byte* p = buffer)
            {
                var done = 0;
                while (done < buffer.Length)
                {
                    var n = Native.send((int)fd.DangerousGetHandle(), p + done, buffer.Length - done, Native.MSG_NOSIGNAL);
                    if (n >= 0) { done += (int)n; continue; }
                    if (Marshal.GetLastPInvokeError() == Native.EINTR) continue;
                    throw Native.Error("send");
                }
            }
        }
        finally
        {
            if (added) fd.DangerousRelease();
        }
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        await ReadAsync(buffer.AsMemory(offset, count), ct);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) =>
        new(Blocking(() => Read(buffer.Span), ct));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct) =>
        new(Blocking(() => { Write(buffer.Span); return 0; }, ct));

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Ends the write direction so the peer reads EOF while keeping reads open.</summary>
    public void ShutWrite()
    {
        if (Volatile.Read(ref _shut) != 0) return;
        var added = false;
        try
        {
            fd.DangerousAddRef(ref added);
            _ = Native.shutdown((int)fd.DangerousGetHandle(), Native.SHUT_WR);
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (added) fd.DangerousRelease();
        }
    }

    /// <summary>Ends both directions: a blocked read or write returns.</summary>
    public void Shut()
    {
        if (Interlocked.Exchange(ref _shut, 1) != 0) return;
        var added = false;
        try
        {
            fd.DangerousAddRef(ref added);
            _ = Native.shutdown((int)fd.DangerousGetHandle(), Native.SHUT_RDWR);
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (added) fd.DangerousRelease();
        }
    }

    private async Task<int> Blocking(Func<int> call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using (ct.Register(Shut))
        {
            var result = await Task.Run(call, CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return result;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Shut();
            fd.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static unsafe partial class Native
{
    public const int AF_VSOCK = 40;
    public const int SOCK_STREAM = 1;
    public const int SOCK_CLOEXEC = 0x80000;
    public const int SHUT_WR = 1;
    public const int SHUT_RDWR = 2;
    public const int MSG_NOSIGNAL = 0x4000;
    public const int EINTR = 4;
    public const int ECONNABORTED = 103;
    public const int EMFILE = 24;
    public const int ENFILE = 23;
    public const int ENOBUFS = 105;
    public const int ENOMEM = 12;
    public const int PR_SET_NAME = 15;
    public const int SockaddrVmSize = 16;

    /// <summary><c>struct sockaddr_vm</c> (linux/vm_sockets.h): 16 bytes.</summary>
    [StructLayout(LayoutKind.Sequential, Size = SockaddrVmSize)]
    public struct SockaddrVm
    {
        public ushort Family;
        public ushort Reserved1;
        public uint Port;
        public uint Cid;
        public byte Flags;
        public byte Zero0, Zero1, Zero2;
    }

    [LibraryImport("libc", SetLastError = true)] public static partial int socket(int domain, int type, int protocol);
    [LibraryImport("libc", SetLastError = true)] public static partial int bind(int fd, ref SockaddrVm address, int length);
    [LibraryImport("libc", SetLastError = true)] public static partial int listen(int fd, int backlog);
    [LibraryImport("libc", SetLastError = true)] public static partial int accept4(int fd, ref SockaddrVm address, ref int length, int flags);
    [LibraryImport("libc", SetLastError = true)] public static partial nint read(int fd, byte* buffer, nint count);
    [LibraryImport("libc", SetLastError = true)] public static partial nint send(int fd, byte* buffer, nint count, int flags);
    [LibraryImport("libc", SetLastError = true)] public static partial int shutdown(int fd, int how);
    [LibraryImport("libc", SetLastError = true)] public static partial int kill(int pid, int signal);
    [LibraryImport("libc", SetLastError = true)] public static partial int prctl(int option, byte* arg2, nint arg3, nint arg4, nint arg5);

    /// <summary>Names this process (<c>/proc/self/comm</c>): the agent runs through the lower's loader, whose name it would otherwise have.</summary>
    public static void SetName(string name)
    {
        var bytes = new byte[16];
        System.Text.Encoding.ASCII.GetBytes(name.AsSpan(0, Math.Min(name.Length, 15)), bytes);
        fixed (byte* p = bytes) _ = prctl(PR_SET_NAME, p, 0, 0, 0);
    }

    public static IOException Error(string what) => new($"{what} failed (errno {Marshal.GetLastPInvokeError()}).");
}
