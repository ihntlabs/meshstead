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
    public async Task a_failed_start_ends_with_a_code_and_the_service_is_not_dumpable()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The service runs on Linux.");
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));
        File.Exists(dotnet).ShouldBeTrue($"control: the runtime's dotnet is at {dotnet}");
        var start = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        // The doctor's first check is the VM folder (the account's own, 0700); this computer's /dev/kvm is what has to fail the start.
        var egress = SandboxEgressArgs.NewFolder();
        Directory.CreateDirectory(Path.Combine(egress, "vm"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string[] args =
        [
            Path.Combine(AppContext.BaseDirectory, "Meshstead.Sandbox.dll"),
            $"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", "--Sandbox:Backend=microvm", "--Sandbox:KvmGid=0",
            .. SandboxEgressArgs.For(folder: egress), "--urls=http://127.0.0.1:0",
        ];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("Sandbox__", StringComparison.OrdinalIgnoreCase) || k.StartsWith("ASPNETCORE_", StringComparison.Ordinal)).ToList())
            start.Environment.Remove(name);

        using var service = Process.Start(start)!;
        var stdout = service.StandardOutput.ReadToEndAsync(Ct);
        var stderr = service.StandardError.ReadToEndAsync(Ct);
        // While a process is not dumpable the kernel shows its /proc files as root's. Once its memory is gone (it is exiting, or a zombie)
        // it shows them as root's and refuses reads whatever it was, so neither a refused read nor a root owner is evidence on its own: a
        // sample counts only when the process still had its memory before and after its owner was read. Watched until the process ends.
        var rootOwned = false;
        var userOwned = false;
        var clock = Stopwatch.StartNew();
        while (!service.HasExited && clock.Elapsed < TimeSpan.FromSeconds(60))
        {
            var before = HasMemory(service.Id);
            var owner = Owner($"/proc/{service.Id}/environ");
            if (before && HasMemory(service.Id))
            {
                if (owner == 0) rootOwned = true;
                else if (owner > 0) userOwned = true;
            }
            await Task.Delay(1, Ct);
        }
        await service.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        service.ExitCode.ShouldBe(1, $"a failed start did not end with its code:\n{await stdout}\n{await stderr}");
        var said = await stderr;
        said.ShouldContain("The sandbox did not start: ", Case.Sensitive, "the failed start did not say why");
        said.ShouldContain("/dev/kvm", Case.Sensitive, "the failed start did not give the KVM check's sentence");
        userOwned.ShouldBeTrue("control: the process was watched while the runtime loaded");
        rootOwned.ShouldBeTrue("the service's /proc files stayed its user's: it did not make itself non-dumpable");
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
