using System.Diagnostics;
using System.Text;
using Meshstead.GuestProtocol;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>How a VMM ended: its exit status as the reap saw it (128 + the signal for a signal), and what made it end.</summary>
public sealed record VmmExit(int ExitCode, VmmEnd Cause);

public enum VmmEnd
{
    /// <summary>It exited by itself (the guest powered off, or the VMM failed).</summary>
    ByItself,
    /// <summary>This process killed it (<see cref="VmmProcess.KillAsync"/>, a failed start, or a stop past its grace).</summary>
    Killed,
    /// <summary>This process asked it to stop (<see cref="VmmProcess.StopAsync"/>) and it did, within the grace.</summary>
    Stopped,
    /// <summary>The guest rebooted (a reboot or a panic), and this process killed the VMM before the new guest could be driven.</summary>
    GuestRebooted,
}

/// <summary>
/// A VMM whose guest agent answered the launcher's Hello with AlreadyBound: something else sent a Hello with this boot's secret
/// first. Only this process and this VM's own VMM have the secret (its disk is in the machine's own host folder), so this is a
/// COMPROMISE outcome, not a retryable failure: the VMM has been killed, and the backend (T6) must log it loudly, discard the
/// machine's layer.img, and not boot that key again by itself.
/// </summary>
public sealed class GuestAlreadyBoundException() : Exception("Something other than the sandbox knew this machine's boot secret and bound its guest first; the machine was stopped.");

/// <summary>A VMM that exited before its guest agent answered the first Hello.</summary>
public sealed class VmmExitedException(VmmExit exit) : Exception($"The machine's VMM exited before its guest answered (exit status {exit.ExitCode}).")
{
    public VmmExit Exit { get; } = exit;
}

/// <summary>
/// One machine's cloud-hypervisor, as a direct child of this process (D3, option B: no systemd, no API socket). The spawn is
/// <c>/bin/sh -c 'umask 077 &amp;&amp; echo 500 &gt; /proc/self/oom_score_adj &amp;&amp; unset PWD &amp;&amp; exec /usr/bin/nice -n 10 "$@"' sh &lt;VMM argv&gt;</c>:
/// the shell sets the mode of what CH creates (its sockets) and makes the VMM, not the service, what the kernel's OOM killer
/// prefers, then becomes the VMM at nice 10. The child gets an empty environment (none of this process's variables, its tokens
/// among them; the shell's own PWD is unset too), a closed stdin, a stdout that is watched for one event (below) and a stderr
/// that is read and dropped.
/// <para>
/// A guest reboot or panic (<c>panic=-1</c> turns a panic into a reboot) is a reset to cloud-hypervisor v54, which then boots a
/// new guest in the same VMM: a guest whose agent is unbound, which anyone who can reach <c>sock/v</c> could bind. v54 has no
/// option to exit on a reset (<c>--guest-reset-action=exit-vmm</c> is unreleased), so the VMM writes its lifecycle events to its
/// stdout (<c>--event-monitor fd=1</c>) and this process kills it at the first <c>rebooting</c> event. The event comes from the
/// VMM, before it rebuilds the VM; nothing a machine's guest writes reaches that stream (no serial port, no console). The probe
/// is the exception: its serial is the VMM's stdout too, so a probe guest could write the token and get itself killed; T8 gives
/// the probe's serial a stream of its own before it reads that serial.
/// </para>
/// <para>
/// The boot's <see cref="BootSecret"/> is drawn per spawn and handed to the guest on a channel only this VM's VMM has: a small
/// read-only disk (<see cref="MachineFolders.BootSecretImage"/>, 0600, in the machine's host folder, which landlock gives no other
/// VMM), removed once the guest has answered (<see cref="StartAsync"/>) or the VMM has ended. The agent accepts only a Hello
/// that carries it. <see cref="StartAsync"/> sends the first Hello and kills the VMM when the agent answers AlreadyBound
/// (<see cref="GuestAlreadyBoundException"/>: a compromise).
/// </para>
/// </summary>
public sealed partial class VmmProcess : IVmm
{
    public const string Shell = "/bin/sh";
    public const string Nice = "/usr/bin/nice";
    public const int OomScoreAdj = 500;
    public const int Niceness = 10;

    /// <summary>The spawn's shell script; the VMM's argv follows as its positional parameters.</summary>
    public const string SpawnScript = "umask 077 && echo 500 > /proc/self/oom_score_adj && unset PWD && exec /usr/bin/nice -n 10 \"$@\"";

    /// <summary>The event (in the VMM's own event stream) that marks a guest reset.</summary>
    private static readonly byte[] Rebooting = "\"rebooting\""u8.ToArray();

    private readonly Process _process;
    private readonly TaskCompletionSource<VmmExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile int _cause = (int)VmmEnd.ByItself;

    private VmmProcess(Process process, VmmSpec spec, BootSecret secret)
    {
        _process = process;
        Spec = spec;
        Secret = secret;
        Pid = process.Id;
    }

    public VmmSpec Spec { get; }
    public int Pid { get; }

    /// <summary>This boot's secret: in this process's memory only.</summary>
    public BootSecret Secret { get; }

    /// <summary>What the guest agent said to the first Hello (<see cref="StartAsync"/>); null for a VMM only spawned.</summary>
    public GuestHello? Hello { get; private set; }

    /// <summary>Completes once the VMM has been reaped: the only confirmation that it stopped.</summary>
    public Task<VmmExit> Exited => _exited.Task;

    public bool IsRunning => !_exited.Task.IsCompleted;

    /// <summary>The whole argv of the spawn: absolute heads, then the VMM's argv (every path in it absolute too).</summary>
    public static IReadOnlyList<string> SpawnArgv(VmmSpec spec) => [Shell, "-c", SpawnScript, "sh", .. VmmArgv.For(spec)];

    /// <summary>The spawn as <see cref="Process.Start(ProcessStartInfo)"/> takes it: an empty environment, every stream redirected.</summary>
    internal static ProcessStartInfo StartInfo(VmmSpec spec)
    {
        var argv = SpawnArgv(spec);
        var start = new ProcessStartInfo(argv[0])
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
        };
        foreach (var arg in argv.Skip(1)) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        return start;
    }

    /// <summary>Spawns the VMM and binds its guest (the first Hello, with a fresh secret), or kills it and throws.</summary>
    public static Task<VmmProcess> StartAsync(VmmSpec spec, CancellationToken ct) => StartAsync(spec, ct, beforeHello: null);

    /// <summary><paramref name="beforeHello"/>: the tests' hook, run between the spawn and the first Hello.</summary>
    internal static async Task<VmmProcess> StartAsync(VmmSpec spec, CancellationToken ct, Func<VmmProcess, Task>? beforeHello)
    {
        var vmm = Spawn(spec);
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _ = vmm.Exited.ContinueWith(_ =>
            {
                try { bound.Cancel(); } catch (ObjectDisposedException) { }
            }, TaskScheduler.Default);
            if (beforeHello is not null) await beforeHello(vmm);
            HelloResult result;
            try
            {
                result = await GuestClient.HelloAsync(spec.Folders.VsockSocket, vmm.Secret, bound.Token);
            }
            catch (OperationCanceledException) when (vmm.Exited.IsCompleted && !ct.IsCancellationRequested)
            {
                throw new VmmExitedException(await vmm.Exited);
            }
            switch (result)
            {
                case HelloResult.Bound { Hello: var hello } when hello.Protocol == GuestWire.Version:
                    vmm.Hello = hello;
                    vmm.RemoveSecretDisk();
                    return vmm;
                case HelloResult.Bound { Hello: var hello }:
                    throw new GuestProtocolException($"The guest speaks protocol {hello.Protocol}; this sandbox speaks {GuestWire.Version}.");
                default:
                    throw new GuestAlreadyBoundException();
            }
        }
        catch
        {
            await vmm.KillAsync();
            throw;
        }
    }

    /// <summary>Spawns the VMM only (no Hello): the start of <see cref="StartAsync"/>, and the tests' boots that run no agent.</summary>
    internal static VmmProcess Spawn(VmmSpec spec)
    {
        var secret = BootSecret.Create();
        WriteSecretDisk(spec.Folders.BootSecretImage, secret);
        Process process;
        try
        {
            process = Process.Start(StartInfo(spec)) ?? throw new InvalidOperationException("The VMM did not start.");
        }
        catch
        {
            File.Delete(spec.Folders.BootSecretImage);
            throw;
        }
        process.StandardInput.Close();
        var vmm = new VmmProcess(process, spec, secret);
        _ = vmm.WatchEventsAsync(process.StandardOutput.BaseStream);
        _ = DrainAsync(process.StandardError.BaseStream);
        _ = vmm.ReapAsync();
        return vmm;
    }

    /// <summary>
    /// SIGTERM (cloud-hypervisor then shuts the VM down and exits; the exit is <see cref="VmmEnd.Stopped"/>), SIGKILL after
    /// <paramref name="grace"/>; returns after the reap.
    /// </summary>
    public async Task<VmmExit> StopAsync(TimeSpan grace)
    {
        if (IsRunning && !_process.HasExited)
        {
            Interlocked.CompareExchange(ref _cause, (int)VmmEnd.Stopped, (int)VmmEnd.ByItself);
            // Not reaped yet (HasExited was false a moment ago), so the pid is very likely still this child's; a reap between the
            // check and the signal could let it be reused. A pidfd (pidfd_send_signal) would close that; T6's.
            _ = Native.kill(Pid, Native.SIGTERM);
            if (await Task.WhenAny(Exited, Task.Delay(grace)) != Exited)
            {
                Interlocked.Exchange(ref _cause, (int)VmmEnd.Killed);
                try { _process.Kill(); } catch (InvalidOperationException) { }
            }
        }
        return await Exited;
    }

    /// <summary>SIGKILL; returns after the reap.</summary>
    public async Task<VmmExit> KillAsync() => await KillAsync(VmmEnd.Killed);

    /// <summary>SIGKILL, without waiting for the reap (<see cref="Exited"/> says when it came): the caller bounds its own wait.</summary>
    public void Kill()
    {
        if (!IsRunning) return;
        Interlocked.CompareExchange(ref _cause, (int)VmmEnd.Killed, (int)VmmEnd.ByItself);
        try { _process.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private async Task<VmmExit> KillAsync(VmmEnd cause)
    {
        if (IsRunning)
        {
            Interlocked.CompareExchange(ref _cause, (int)cause, (int)VmmEnd.ByItself);
            try { _process.Kill(); } catch (InvalidOperationException) { }
        }
        return await Exited;
    }

    private async Task ReapAsync()
    {
        await _process.WaitForExitAsync();
        RemoveSecretDisk();
        _exited.TrySetResult(new VmmExit(_process.ExitCode, (VmmEnd)_cause));
    }

    /// <summary>
    /// The boot's secret as a 4 KiB disk image: the secret, then zeros. Made new, 0600, in the service's own folder (a stale one,
    /// left by a crash, is replaced: the folder is the service's only, so nothing in it is a VMM's).
    /// </summary>
    private static void WriteSecretDisk(string path, BootSecret secret)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("MicroVMs run on Linux only.");
        File.Delete(path);
        var image = new byte[4096];
        secret.Bytes.Span.CopyTo(image);
        using (var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
            file.Write(image);
        Array.Clear(image);
    }

    /// <summary>Removes the secret's disk from the host: the VMM has had it open since it started, and the guest has read it.</summary>
    private void RemoveSecretDisk()
    {
        try { File.Delete(Spec.Folders.BootSecretImage); } catch (IOException) { }
    }

    /// <summary>The VMM's event stream: kept only long enough to see a <c>rebooting</c> event, then dropped.</summary>
    private async Task WatchEventsAsync(Stream events)
    {
        var buffer = new byte[4096];
        var tail = new byte[Rebooting.Length - 1];
        var tailLength = 0;
        try
        {
            int n;
            while ((n = await events.ReadAsync(buffer)) > 0)
            {
                // The token may straddle two reads: look at the end of the last read and this one together.
                var window = new byte[tailLength + n];
                tail.AsSpan(0, tailLength).CopyTo(window);
                buffer.AsSpan(0, n).CopyTo(window.AsSpan(tailLength));
                if (window.AsSpan().IndexOf(Rebooting) >= 0)
                {
                    await KillAsync(VmmEnd.GuestRebooted);
                    return;
                }
                tailLength = Math.Min(tail.Length, window.Length);
                window.AsSpan(window.Length - tailLength).CopyTo(tail);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private static async Task DrainAsync(Stream stream)
    {
        var buffer = new byte[4096];
        try { while (await stream.ReadAsync(buffer) > 0) { } }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await KillAsync();
        _process.Dispose();
    }

    private static partial class Native
    {
        public const int SIGTERM = 15;
        [System.Runtime.InteropServices.LibraryImport("libc", SetLastError = true)] public static partial int kill(int pid, int signal);
    }
}

/// <summary>
/// One spawned VMM as the backend holds it: its pid, its boot's secret, its reap, and a kill that does not wait. The backend bounds
/// every wait for <see cref="Exited"/> itself, so a VMM that is never reaped (a process stuck in the kernel) cannot hold it.
/// </summary>
internal interface IVmm : IAsyncDisposable
{
    int Pid { get; }
    BootSecret Secret { get; }
    /// <summary>Completes once the VMM has been reaped: the only confirmation that it stopped.</summary>
    Task<VmmExit> Exited { get; }
    /// <summary>SIGKILL, returning at once.</summary>
    void Kill();
}

/// <summary>Spawns a machine's VMM (<see cref="VmmProcess.Spawn"/> in the product; a stand-in in the tests).</summary>
internal interface IVmmLauncher
{
    IVmm Spawn(VmmSpec spec);
}

/// <summary>The product's launcher: <see cref="VmmProcess.Spawn"/>, a direct child of this process.</summary>
internal sealed class VmmLauncher : IVmmLauncher
{
    public IVmm Spawn(VmmSpec spec) => VmmProcess.Spawn(spec);
}
