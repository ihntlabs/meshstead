using System.Diagnostics;
using System.Runtime.InteropServices;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// The service's own process, run as it is deployed (<c>dotnet Meshstead.Sandbox.dll</c>, the build beside these tests): a start that
/// fails (here, the microVM backend on a computer whose <c>/dev/kvm</c> it was not given) ends the process with exit code 1 and the
/// check's sentence, never an abort; and once its <c>Main</c> runs it is not dumpable, so nothing else of its user can read its
/// <c>/proc</c> environment (where its tokens are): its <c>/proc</c> files are then root's while it runs.
/// </summary>
public sealed class ServiceProcessTests
{
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task a_failed_start_ends_with_a_code()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The service runs on Linux.");
        var egress = SandboxEgressArgs.NewFolder();
        try
        {
            using var service = StartService("microvm", egress, ["--Sandbox:KvmGid=0"]);
            var stdout = service.StandardOutput.ReadToEndAsync(Ct);
            var stderr = service.StandardError.ReadToEndAsync(Ct);
            await service.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

            service.ExitCode.ShouldBe(1, $"a failed start did not end with its code:\n{await stdout}\n{await stderr}");
            var said = await stderr;
            said.ShouldContain("The sandbox did not start: ", Case.Sensitive, "the failed start did not say why");
            said.ShouldContain("/dev/kvm", Case.Sensitive, "the failed start did not give the KVM check's sentence");
        }
        finally
        {
            TryDeleteFolder(egress);
        }
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task a_running_service_is_not_dumpable()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The service runs on Linux.");
        var selfOwner = Owner($"/proc/{Environment.ProcessId}/environ");
        Assert.SkipWhen(selfOwner == 0, "Running as root; non-dumpable /proc ownership requires a non-root user.");
        (selfOwner > 0).ShouldBeTrue("control: statx reads non-root /proc uid > 0 on this kernel");

        var egress = SandboxEgressArgs.NewFolder();
        try
        {
            using var service = StartService("none", egress);
            try
            {
                var stderrTask = service.StandardError.ReadToEndAsync(Ct);
                var listening = false;
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(30));

                while (!waitCts.IsCancellationRequested)
                {
                    var line = await service.StandardOutput.ReadLineAsync(waitCts.Token);
                    if (line is null) break;
                    if (line.Contains("Now listening on:", StringComparison.Ordinal))
                    {
                        listening = true;
                        break;
                    }
                }

                if (!listening)
                {
                    var err = await stderrTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
                    Assert.Fail($"Sandbox service did not start listening (exited={service.HasExited}, exitCode={(service.HasExited ? service.ExitCode.ToString() : "n/a")}): {err}");
                }

                var before = HasMemory(service.Id);
                var owner = Owner($"/proc/{service.Id}/environ");
                var after = HasMemory(service.Id);

                before.ShouldBeTrue("the running service had resident memory before reading /proc");
                after.ShouldBeTrue("the running service still had resident memory after reading /proc");
                owner.ShouldBe(0, "the service's /proc files stayed its user's: it did not make itself non-dumpable");
            }
            finally
            {
                if (!service.HasExited)
                {
                    service.Kill(entireProcessTree: true);
                    await service.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }
        finally
        {
            TryDeleteFolder(egress);
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static Process StartService(string backend, string egress, string[]? extraArgs = null)
    {
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));
        File.Exists(dotnet).ShouldBeTrue($"control: the runtime's dotnet is at {dotnet}");
        var start = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        Directory.CreateDirectory(Path.Combine(egress, "vm"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string[] args =
        [
            Path.Combine(AppContext.BaseDirectory, "Meshstead.Sandbox.dll"),
            $"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}",
            $"--Sandbox:Backend={backend}",
            .. extraArgs ?? [],
            .. SandboxEgressArgs.For(folder: egress),
            "--urls=http://127.0.0.1:0",
        ];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("Sandbox__", StringComparison.OrdinalIgnoreCase) || k.StartsWith("ASPNETCORE_", StringComparison.Ordinal)).ToList())
            start.Environment.Remove(name);

        return Process.Start(start)!;
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Whether the process still has its memory (its status names its resident set): not exiting, not a zombie.</summary>
    private static bool HasMemory(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/status").Contains("\nVmRSS:", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>The owner of <paramref name="path"/> (statx, the same layout on every architecture); -1 when it cannot be read.</summary>
    private static long Owner(string path)
    {
        const int AT_FDCWD = -100, STATX_UID = 0x8;
        var buffer = new byte[256];
        if (statx(AT_FDCWD, path, 0, STATX_UID, buffer) != 0 || (BitConverter.ToUInt32(buffer, 0) & STATX_UID) == 0) return -1;
        return BitConverter.ToUInt32(buffer, 20);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
