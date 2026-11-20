using Meshstead.GuestProtocol;
using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The launcher, with no KVM (plan T2, row 15; these run everywhere): the spawn's argv and start info are pinned, and a stand-in
/// for cloud-hypervisor (a script at the VMM's path in a VM folder of the test's own) shows what the real one is given: an empty
/// environment, umask 077, oom_score_adj 500 and nice 10. The same stand-in shows the reboot watch and the exit before Hello.
/// </summary>
public sealed class VmmProcessTests : IDisposable
{
    private const string Prefix = "meshstead-ws";
    private const string Key = "p-0123456789abcdef0123456789abcdef-alice";
    private readonly List<string> _temp = [];

    private static VmmSpec Spec(string vm) => new(MachineFolders.For(vm, Prefix, Key), GuestProfile.Person, 2, 2048, 1024, 512);

    [Fact]
    public void the_spawn_is_pinned()
    {
        const string Vm = "/run/meshstead-egress/vm";
        var spec = Spec(Vm);
        var argv = VmmProcess.SpawnArgv(spec);
        argv.Take(4).ShouldBe(["/bin/sh", "-c", "umask 077 && echo 500 > /proc/self/oom_score_adj && unset PWD && exec /usr/bin/nice -n 10 \"$@\"", "sh"]);
        argv.Skip(4).ShouldBe(VmmArgv.For(spec));
        // Absolute heads: the shell, nice, and the VMM itself, which lives in the read-only shared folder.
        argv[0].ShouldStartWith("/");
        argv[4].ShouldBe(Vm + "/shared/bin/cloud-hypervisor");
        argv.ShouldNotContain("--api-socket");
        // One path map: every path in the VMM's argv is the service's own path in the VM folder.
        argv.Skip(4).Where(a => a.Contains('/', StringComparison.Ordinal) && !a.StartsWith("src=/dev/", StringComparison.Ordinal) && !a.StartsWith("root=", StringComparison.Ordinal))
            .ShouldAllBe(a => a.Contains(Vm + "/", StringComparison.Ordinal));

        var start = VmmProcess.StartInfo(spec);
        start.FileName.ShouldBe("/bin/sh");
        start.ArgumentList.ShouldBe(argv.Skip(1));
        start.Environment.ShouldBeEmpty();
        start.UseShellExecute.ShouldBeFalse();
        (start.RedirectStandardInput, start.RedirectStandardOutput, start.RedirectStandardError).ShouldBe((true, true, true));
        BootSecret.Create().ToString().ShouldBe("(a boot secret)");
    }

    /// <summary>
    /// The secret's forms a leak could take: its raw bytes, its hex (either case) and its base64. A failure names the form and the
    /// place, never the bytes (no secret, not even a test's, goes to a log).
    /// </summary>
    internal static void ShouldNotHold(byte[] haystack, BootSecret secret, string what)
    {
        var raw = secret.Bytes.ToArray();
        (haystack.AsSpan().IndexOf(raw) >= 0).ShouldBeFalse($"the secret's bytes are in {what}");
        var text = System.Text.Encoding.Latin1.GetString(haystack);
        foreach (var (name, form) in new[] { ("hex", Convert.ToHexString(raw)), ("lowercase hex", Convert.ToHexStringLower(raw)), ("base64", Convert.ToBase64String(raw)) })
            text.Contains(form, StringComparison.Ordinal).ShouldBeFalse($"the secret's {name} is in {what}");
    }

    /// <summary>
    /// The boot's secret reaches the VMM only as its disk: a stand-in VMM that waits is read from /proc, and the spawn's secret is
    /// in neither its argv nor its environment (nor the kernel command line it is given); its disk is the host folder's 4 KiB
    /// 0600 file, which holds it, and which is gone once the VMM has ended.
    /// </summary>
    [Fact]
    public async Task the_secret_reaches_the_vmm_only_as_its_disk()
    {
        // The stand-in stays the process the spawn exec'd (no exec of its own), so /proc shows what the VMM was given.
        var vm = StandIn("""
            #!/bin/sh
            while :; do sleep 0.2; done
            """);
        var spec = Spec(vm);
        await using var vmm = VmmProcess.Spawn(spec);
        await Task.Delay(300);
        var cmdline = await File.ReadAllBytesAsync($"/proc/{vmm.Pid}/cmdline");
        var environ = await File.ReadAllBytesAsync($"/proc/{vmm.Pid}/environ");
        cmdline.Length.ShouldBeGreaterThan(0, "the precondition: the stand-in's argv was read");
        ShouldNotHold(cmdline, vmm.Secret, "the VMM's argv");
        ShouldNotHold(environ, vmm.Secret, "the VMM's environment");
        ShouldNotHold(System.Text.Encoding.UTF8.GetBytes(string.Join("\0", VmmProcess.SpawnArgv(spec))), vmm.Secret, "the spawn's argv and kernel command line");

        var disk = spec.Folders.BootSecretImage;
        File.GetUnixFileMode(disk).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var image = await File.ReadAllBytesAsync(disk);
        image.Length.ShouldBe(4096);
        vmm.Secret.Matches(image.AsSpan(0, GuestLimits.SecretBytes)).ShouldBeTrue("the disk does not hold the boot's secret");
        image.AsSpan(GuestLimits.SecretBytes).ContainsAnyExcept((byte)0).ShouldBeFalse();
        System.Text.Encoding.UTF8.GetString(cmdline).ShouldContain(disk, Case.Sensitive, "the VMM is not given the disk");

        await vmm.KillAsync();
        File.Exists(disk).ShouldBeFalse("the secret's disk outlived its VMM");
    }

    /// <summary>
    /// What the VMM is given, seen by a stand-in at the VMM's path: no variable at all (its environment as exec gave it, from
    /// /proc: the stand-in's own shell adds PWD later), umask 077, oom_score_adj 500, nice 10.
    /// </summary>
    [Fact]
    public async Task the_vmm_gets_an_empty_environment_umask_077_oom_500_and_nice_10()
    {
        const string Sentinel = "MESHSTEAD_T2_SENTINEL_TOKEN";
        Environment.SetEnvironmentVariable(Sentinel, "leaked");
        try
        {
            var vm = StandIn("""
                #!/bin/sh
                { /usr/bin/tr '\0' '\n' < /proc/$$/environ | /usr/bin/sed -n 's/^./env &/p'; echo "umask $(umask)"; echo "oom $(cat /proc/self/oom_score_adj)"; echo "nice $(/usr/bin/nice)"; echo "args $#"; } > "$(dirname "$0")/report"
                """);
            var spec = Spec(vm);
            await using var vmm = VmmProcess.Spawn(spec);
            var exit = await vmm.Exited.WaitAsync(TimeSpan.FromSeconds(10));
            exit.ShouldBe(new VmmExit(0, VmmEnd.ByItself));
            var report = File.ReadAllLines(Path.Combine(MachineFolders.Shared(vm), "bin", "report"));
            report.Where(l => l.StartsWith("env ", StringComparison.Ordinal)).ShouldBeEmpty("the VMM had an environment: " + string.Join(" | ", report));
            report.ShouldContain("umask 0077");
            report.ShouldContain("oom 500");
            report.ShouldContain("nice 10");
            report.ShouldContain($"args {VmmArgv.For(spec).Count - 1}");
        }
        finally
        {
            Environment.SetEnvironmentVariable(Sentinel, null);
        }
    }

    /// <summary>
    /// A guest reset shows on the VMM's event stream as a "rebooting" event (pretty-printed JSON, as cloud-hypervisor v54 writes it);
    /// the launcher kills the VMM at once and says why. Here the stand-in writes the event split across two writes and then waits.
    /// </summary>
    [Fact]
    public async Task a_rebooting_event_kills_the_vmm()
    {
        var vm = StandIn("""
            #!/bin/sh
            printf '{\n  "timestamp": {"secs": 0, "nanos": 1},\n  "source": "vm",\n  "event": "boo'
            sleep 0.2
            printf 'ted",\n  "properties": null\n}\n\n'
            sleep 0.2
            printf '{\n  "timestamp": {"secs": 1, "nanos": 1},\n  "source": "vm",\n  "event": "reboo'
            sleep 0.2
            printf 'ting",\n  "properties": null\n}\n\n'
            exec sleep 30
            """);
        await using var vmm = VmmProcess.Spawn(Spec(vm));
        var exit = await vmm.Exited.WaitAsync(TimeSpan.FromSeconds(10));
        exit.Cause.ShouldBe(VmmEnd.GuestRebooted);
        exit.ExitCode.ShouldBe(128 + 9);
    }

    /// <summary>A booted event alone (the first boot) is not a reboot: the VMM is left running.</summary>
    [Fact]
    public async Task a_first_boot_event_leaves_the_vmm_running()
    {
        var vm = StandIn("""
            #!/bin/sh
            printf '{\n  "timestamp": {"secs": 0, "nanos": 1},\n  "source": "vm",\n  "event": "booted",\n  "properties": null\n}\n\n'
            exec sleep 30
            """);
        await using var vmm = VmmProcess.Spawn(Spec(vm));
        (await Task.WhenAny(vmm.Exited, Task.Delay(1500))).ShouldNotBe(vmm.Exited);
        (await vmm.KillAsync()).Cause.ShouldBe(VmmEnd.Killed);
    }

    /// <summary>A VMM that exits by itself (before any guest could answer): its reap says so, with its status, and its boot secret is gone from the host.</summary>
    [Fact]
    public async Task a_vmm_that_exits_by_itself_is_reaped_with_its_status()
    {
        var vm = StandIn("""
            #!/bin/sh
            exit 3
            """);
        await using var vmm = VmmProcess.Spawn(Spec(vm));
        (await vmm.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ShouldBe(new VmmExit(3, VmmEnd.ByItself));
        File.Exists(Spec(vm).Folders.BootSecretImage).ShouldBeFalse("the boot's secret was left on the host's disk after its VMM ended");
    }

    /// <summary>A VM folder of the test's own whose VMM is <paramref name="script"/>, with the machine's folders made.</summary>
    private string StandIn(string script)
    {
        var vm = Path.Combine(Path.GetTempPath(), "mstest-vmm-" + Guid.NewGuid().ToString("N")[..8]);
        _temp.Add(vm);
        var bin = Path.Combine(MachineFolders.Shared(vm), "bin");
        Directory.CreateDirectory(bin);
        var hypervisor = MachineFolders.Hypervisor(vm);
        File.WriteAllText(hypervisor, script.Replace("\r", "", StringComparison.Ordinal) + "\n");
        File.SetUnixFileMode(hypervisor, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        MachineFolders.For(vm, Prefix, Key).Create();
        return vm;
    }

    public void Dispose()
    {
        foreach (var f in _temp) if (Directory.Exists(f)) Directory.Delete(f, recursive: true);
    }
}
