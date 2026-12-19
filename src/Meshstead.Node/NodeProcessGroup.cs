using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Meshstead.Node;

/// <summary>
/// Wraps a spawned child shell process in an OS process group (Unix <c>setsid</c>/<c>setpgid</c> + <c>kill(-pgid, SIGKILL)</c>,
/// Windows <c>JobObject</c> with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>) so timeout, cancellation, or
/// 15-second disconnect grace expiry reliably tears down the entire descendant process tree.
/// </summary>
public sealed partial class NodeProcessGroup : IDisposable
{
    private const int SigKill = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    private readonly Process _process;
    private readonly int _unixPgid;
    private nint _windowsJobHandle;
    private int _killed;
    private bool _disposed;

    private NodeProcessGroup(Process process, int unixPgid, nint windowsJobHandle)
    {
        _process = process;
        _unixPgid = unixPgid;
        _windowsJobHandle = windowsJobHandle;
    }

    public Process Process => _process;
    public int ProcessId => _process.Id;
    public int UnixProcessGroupId => _unixPgid;

    public static NodeProcessGroup StartShell(
        string command,
        string workingDirectory,
        IReadOnlyDictionary<string, string> cleanEnvironment,
        bool keepStdinOpen = false)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var usedSetsid = false;
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = ResolveWindowsShell(cleanEnvironment);
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/s");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            var shell = ResolveUnixShell();
            var setsid = ResolveSetsid();
            if (setsid is not null)
            {
                // setsid places the child into a fresh session & process group (pgid == child.pid) before exec'ing sh,
                // guaranteeing every descendant inherits that pgid without a fork/exec race.
                usedSetsid = true;
                psi.FileName = setsid;
                psi.ArgumentList.Add(shell);
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
            }
            else
            {
                psi.FileName = shell;
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
            }
        }

        // Strict Wall-3 environment isolation: clear inherited process env and populate ONLY allowlisted vars.
        psi.Environment.Clear();
        foreach (var (key, value) in cleanEnvironment)
            psi.Environment[key] = value;

        var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start child shell process.");
        }

        // Close stdin immediately unless caller requested interactive stdin (e.g. ws_run with stdin or ws_process_start).
        if (!keepStdinOpen)
        {
            try { process.StandardInput.Close(); } catch { }
        }

        if (OperatingSystem.IsWindows())
        {
            var jobHandle = AttachWindowsJobObject(process);
            return new NodeProcessGroup(process, 0, jobHandle);
        }

        // Best-effort setpgid fallback for platforms without setsid (e.g. macOS): if the child has not yet exec'd,
        // setpgid(pid, pid) puts it in its own process group; otherwise query getpgid(pid).
        // Never call setpgid when launching via setsid: if setpgid beats setsid(2) in the child, getpgrp() == getpid()
        // becomes true and util-linux setsid forks the command into an untracked child and exits 0 immediately.
        var pid = process.Id;
        var selfPgid = UnixGetPgid(0);
        if (!usedSetsid)
            _ = UnixSetPgid(pid, pid);
        var actualPgid = UnixGetPgid(pid);
        var pgid = actualPgid > 0 && actualPgid != selfPgid ? actualPgid : 0;
        return new NodeProcessGroup(process, pgid, nint.Zero);
    }

    /// <summary>
    /// Starts an executable directly (no shell wrapper) inside an OS process group with strict environment isolation.
    /// </summary>
    public static NodeProcessGroup StartExecutable(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> cleanEnvironment,
        bool keepStdinOpen = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var usedSetsid = false;
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = executable;
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
        }
        else
        {
            var setsid = ResolveSetsid();
            if (setsid is not null)
            {
                usedSetsid = true;
                psi.FileName = setsid;
                psi.ArgumentList.Add(executable);
            }
            else
            {
                psi.FileName = executable;
            }
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
        }

        // Strict Wall-3 environment isolation: clear inherited process env and populate ONLY filtered vars.
        psi.Environment.Clear();
        foreach (var (key, value) in cleanEnvironment)
            psi.Environment[key] = value;

        var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Failed to start child process '{executable}'.");
        }

        if (!keepStdinOpen)
        {
            try { process.StandardInput.Close(); } catch { }
        }

        if (OperatingSystem.IsWindows())
        {
            var jobHandle = AttachWindowsJobObject(process);
            return new NodeProcessGroup(process, 0, jobHandle);
        }

        var pid = process.Id;
        var selfPgid = UnixGetPgid(0);
        if (!usedSetsid)
            _ = UnixSetPgid(pid, pid);
        var actualPgid = UnixGetPgid(pid);
        var pgid = actualPgid > 0 && actualPgid != selfPgid ? actualPgid : 0;
        return new NodeProcessGroup(process, pgid, nint.Zero);
    }

    /// <summary>Kills the entire child process group (idempotent).</summary>
    public void Kill()
    {
        if (Interlocked.Exchange(ref _killed, 1) != 0)
            return;

        if (OperatingSystem.IsWindows())
        {
            var job = Interlocked.Exchange(ref _windowsJobHandle, nint.Zero);
            if (job != nint.Zero)
            {
                try { TerminateJobObject(job, 137); } catch { }
                try { CloseHandle(job); } catch { }
            }
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
            return;
        }

        // Unix: send SIGKILL to the entire process group (-pgid), guarding against ever signalling our own pgid.
        var selfPgid = UnixGetPgid(0);
        var pgid = _unixPgid;
        if (pgid <= 0)
        {
            try
            {
                var queried = UnixGetPgid(_process.Id);
                if (queried > 0 && queried != selfPgid)
                    pgid = queried;
            }
            catch { }
        }

        if (pgid > 0 && pgid != selfPgid)
        {
            _ = UnixKill(-pgid, SigKill);
        }

        // Belt-and-suspenders: also kill the .NET process tree handle in case a grandchild escaped or setpgid raced.
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var job = Interlocked.Exchange(ref _windowsJobHandle, nint.Zero);
        if (job != nint.Zero)
        {
            try { CloseHandle(job); } catch { }
        }

        _process.Dispose();
    }

    private static string ResolveWindowsShell(IReadOnlyDictionary<string, string> env)
    {
        if (env.TryGetValue("COMSPEC", out var comspec) && !string.IsNullOrWhiteSpace(comspec))
            return comspec;
        return "cmd.exe";
    }

    private static string ResolveUnixShell()
    {
        if (File.Exists("/bin/sh")) return "/bin/sh";
        if (File.Exists("/usr/bin/sh")) return "/usr/bin/sh";
        return "sh";
    }

    private static string? ResolveSetsid()
    {
        if (OperatingSystem.IsLinux())
        {
            if (File.Exists("/usr/bin/setsid")) return "/usr/bin/setsid";
            if (File.Exists("/bin/setsid")) return "/bin/setsid";
        }
        return null;
    }

    private static unsafe nint AttachWindowsJobObject(Process process)
    {
        var job = CreateJobObjectW(nint.Zero, null);
        if (job == nint.Zero)
            return nint.Zero;

        try
        {
            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };

            var ok = SetInformationJobObject(
                job,
                JobObjectExtendedLimitInformationClass,
                (nint)(&info),
                (uint)sizeof(JobObjectExtendedLimitInformation));
            if (!ok)
            {
                CloseHandle(job);
                return nint.Zero;
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                CloseHandle(job);
                return nint.Zero;
            }

            return job;
        }
        catch
        {
            CloseHandle(job);
            return nint.Zero;
        }
    }

    // ---- Unix libc P/Invoke ----

    [LibraryImport("libc", EntryPoint = "setpgid", SetLastError = true)]
    private static partial int UnixSetPgid(int pid, int pgid);

    [LibraryImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static partial int UnixGetPgid(int pid);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int UnixKill(int pid, int sig);

    // ---- Windows kernel32 JobObject P/Invoke ----

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(
        nint hJob,
        int jobObjectInformationClass,
        nint lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [LibraryImport("kernel32.dll", EntryPoint = "AssignProcessToJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [LibraryImport("kernel32.dll", EntryPoint = "TerminateJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint hJob, uint uExitCode);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
