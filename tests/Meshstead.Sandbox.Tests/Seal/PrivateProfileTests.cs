// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Diagnostics;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// A person's own workspace (<c>p-</c>) on real rootless Podman, through the runner: the agent gets root only through
/// <c>sudo</c>, and root holds the seven capabilities and nothing else; what root still cannot do; the killers end a
/// command's root processes and the agent's alike; a command never has a tty; the fixed <c>/etc</c> files. Shared and
/// scratch workspaces keep no sudo. Each refusal carries its control.
/// </summary>
[Collection("podman")]
public sealed class PrivateProfileTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewPrivateKey();
    private PodmanSandboxRunner _runner = null!;

    public async ValueTask InitializeAsync()
    {
        _runner = await podman.StartRunnerAsync(_prefix);
        (await Run("true")).ExitCode.ShouldBe(0);   // the container exists before any timed command starts
    }

    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    // ---- sudo -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task sudo_gives_root_inside_and_nothing_outside_the_seven()
    {
        var run = await Run("sudo -n id -u && sudo -n grep -E '^Cap(Prm|Eff|Bnd):' /proc/self/status");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stderr.ShouldBeEmpty();
        // CHOWN, DAC_OVERRIDE, FOWNER, FSETID, KILL, SETGID and SETUID (bits 0, 1, 3, 4, 5, 6, 7) and not one more.
        run.Stdout.ShouldBe("0\nCapPrm:\t00000000000000fb\nCapEff:\t00000000000000fb\nCapBnd:\t00000000000000fb\n");
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("scratch")]
    public async Task a_shared_or_scratch_workspace_has_no_sudo(string kind)
    {
        var run = await PodmanFixture.Bash(_runner, PodmanFixture.NewKey(kind), "sudo -n true");
        run.ExitCode.ShouldNotBe(0);
        run.Stderr.ShouldContain("no new privileges");
        // Control: the same command in a person's own workspace.
        var own = await Run("sudo -n true");
        own.ExitCode.ShouldBe(0, own.Stderr);
    }

    // ---- what root still cannot do ----------------------------------------------------------------------------

    /// <summary>
    /// Each row as root (through sudo) in the private workspace, and its control: the same command where the one thing
    /// that refuses it is taken away (a hand-made container of the private set without it), so the row cannot pass for
    /// another reason.
    /// </summary>
    [Theory]
    [InlineData("a user namespace")]
    [InlineData("a mount")]
    [InlineData("a network address")]
    [InlineData("a connection with the proxy unset")]
    [InlineData("the memory limit")]
    [InlineData("the pids limit")]
    [InlineData("/etc/hosts")]
    [InlineData("/etc/hostname")]
    [InlineData("/run/.containerenv")]
    [InlineData("its network socket")]
    public async Task what_root_still_cannot_do(string row)
    {
        var (command, refused, done) = Rows[row];
        var run = await Run(command);
        (run.Stdout + run.Stderr).ShouldContain(refused, Case.Sensitive, Describe(run));
        run.Stdout.ShouldNotContain(done, Case.Sensitive, Describe(run));

        // The control.
        switch (row)
        {
            case "a user namespace":
            case "a mount":
            {
                // Under Podman's default profile instead of ours, the same container lets it through.
                var control = await StartControlAsync(p => p.HostConfig.SecurityOpt = []);
                (await ExecAsync(control, command)).Stdout.ShouldContain(done);
                break;
            }
            case "a network address":
            {
                // With NET_ADMIN, the eighth capability, the address is added.
                var control = await StartControlAsync(p => p.HostConfig.CapAdd = [.. p.HostConfig.CapAdd, "NET_ADMIN"]);
                (await ExecAsync(control, command)).Stdout.ShouldContain(done);
                break;
            }
            case "a connection with the proxy unset":
                // The same script reached its own listener on loopback, so it could connect at all.
                run.Stdout.ShouldContain("loopback answered", Case.Sensitive, Describe(run));
                break;
            case "the memory limit":
            case "the pids limit":
                // The files are container root's: only the read-only mount stops root writing them.
                (await Run("stat -c '%u %a' /sys/fs/cgroup/memory.max /sys/fs/cgroup/pids.max")).Stdout.ShouldBe("0 644\n0 644\n");
                break;
            case "/etc/hosts":
            case "/etc/hostname":
            case "/run/.containerenv":
            {
                // Without the seal's read-only binds, the engine's own file is root's to write (and sits on the host's tmpfs).
                var control = await StartControlAsync(p =>
                    p.HostConfig.Mounts = p.HostConfig.Mounts.Where(m => m.Type != "bind").ToList());
                var written = await ExecAsync(control, command);
                written.Stdout.ShouldContain(done, Case.Sensitive, written.Stderr);
                break;
            }
            case "its network socket":
            {
                // Through a writable bind the socket is root's to replace (on the host it is the sandbox user's own file): another key,
                // its socket really made, its folder bound read-write. The host then finds a link where the socket was.
                (await Run("test -S /run/meshstead/egress.sock && echo socket")).Stdout.ShouldBe("socket\n", "the workspace's own socket is still there");
                var controlKey = PodmanFixture.NewPrivateKey();
                await _runner.Egress.EnsureAsync(controlKey, CancellationToken.None);
                var socket = new FileInfo(_runner.Egress.SocketPath(controlKey));
                try
                {
                    (socket.Exists && socket.LinkTarget is null).ShouldBeTrue("the control's socket is made, and is not a link");
                    var control = await StartControlAsync(p => p.HostConfig.Mounts.Single(m => m.Target == "/run/meshstead").ReadOnly = false, controlKey);
                    var written = await ExecAsync(control, command);
                    written.Stdout.ShouldContain(done, Case.Sensitive, written.Stderr);
                    socket.Refresh();
                    socket.LinkTarget.ShouldBe("/workspace", "root swapped the control's socket for a link");
                }
                finally
                {
                    await _runner.Egress.CloseAsync(controlKey);
                }
                break;
            }
            default: throw new ArgumentOutOfRangeException(nameof(row), row, null);
        }
    }

    /// <summary>Per row: the command, what its refusal says, and what it prints when it is let through.</summary>
    private static readonly Dictionary<string, (string Command, string Refused, string Done)> Rows = new()
    {
        ["a user namespace"] = ("sudo -n unshare -U true && echo unshared", "Operation not permitted", "unshared"),
        // Root lacks SYS_ADMIN; the agent's way round that is a user namespace of its own, which the profile refuses.
        ["a mount"] = ("sudo -n mount -t tmpfs none /mnt && echo mounted; unshare -Urm sh -c 'mount -t tmpfs none /mnt && echo mounted' 2>&1",
            "unshare failed: Operation not permitted", "mounted"),
        // An address on lo:1 is a new (alias) interface: it needs NET_ADMIN. The image has no ip(8), so Python's ioctl.
        ["a network address"] = ("""
            sudo -n python3 -c '
            import socket, fcntl, struct
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            ifr = struct.pack("16sH2s4s8s", b"lo:1", socket.AF_INET, b"\0" * 2, socket.inet_aton("192.168.1.20"), b"\0" * 8)
            try:
                fcntl.ioctl(s, 0x8916, ifr); print("added")
            except OSError as e: print("refused", e.strerror)
            '
            """, "refused Operation not permitted", "added"),
        ["a connection with the proxy unset"] = ("""
            unset http_proxy https_proxy HTTP_PROXY HTTPS_PROXY no_proxy NO_PROXY
            sudo -n python3 -c '
            import socket
            listener = socket.create_server(("127.0.0.1", 0))
            socket.create_connection(listener.getsockname(), 2).close(); print("loopback answered")
            try:
                socket.create_connection(("192.168.1.20", 443), 2); print("connected")
            except OSError as e: print("refused", e.strerror)
            '
            """, "refused Network is unreachable", "connected"),
        ["the memory limit"] = ("sudo -n sh -c 'echo max > /sys/fs/cgroup/memory.max && echo raised'", "Read-only file system", "raised"),
        ["the pids limit"] = ("sudo -n sh -c 'echo max > /sys/fs/cgroup/pids.max && echo raised'", "Read-only file system", "raised"),
        ["/etc/hosts"] = ("sudo -n sh -c 'echo 192.168.1.20 planted >> /etc/hosts && echo written'; sudo -n umount /etc/hosts",
            "Read-only file system", "written"),
        ["/etc/hostname"] = ("sudo -n sh -c 'echo planted >> /etc/hostname && echo written'; sudo -n umount /etc/hostname",
            "Read-only file system", "written"),
        // Podman's own is a read-write bind from the runtime tmpfs, as the /etc files were.
        ["/run/.containerenv"] = ("sudo -n sh -c 'head -c 1048576 /dev/zero >> /run/.containerenv && echo written'; sudo -n umount /run/.containerenv; sudo -n rm -f /run/.containerenv",
            "Read-only file system", "written"),
        // Swapping the socket for a link while the service makes it would have the service chmod the link's target 0666.
        ["its network socket"] = ("sudo -n sh -c 'rm -f /run/meshstead/egress.sock && ln -s /workspace /run/meshstead/egress.sock && echo written'; sudo -n umount /run/meshstead",
            "Read-only file system", "written"),
    };

    // ---- the killers --------------------------------------------------------------------------------------------

    /// <summary>
    /// A command's group holding the agent's own process that ignores TERM and root's (through sudo), past its time. The
    /// timeout's TERM, sent as 10001, reaches neither; only the group killer, as root holding KILL, ends both. A sibling
    /// command keeps the container, so removing it cannot be what ends them; every process is looked for by name
    /// afterwards, never taken from an exit code.
    /// </summary>
    [Fact]
    public async Task a_timed_out_sudo_command_and_its_root_children_are_ended()
    {
        await using var sibling = await SiblingAsync();
        var running = Run("(trap '' TERM; exec sleep 3401) & sudo -n sh -c 'sleep 3402 & sleep 3403'", seconds: 2);
        await Task.Delay(TimeSpan.FromSeconds(1));
        foreach (var sleep in Sleeps(3401, 3403)) (await Count(sleep)).ShouldBe(1, $"control: {sleep} runs");

        (await running).TimedOut.ShouldBeTrue();
        foreach (var sleep in Sleeps(3401, 3403)) await GoneWithin(sleep, TimeSpan.FromSeconds(2));
        await sibling.KeptTheContainerAsync();
    }

    /// <summary>The immediate path (the core gave up on the request) on the same mix of the agent's processes and root's.</summary>
    [Fact]
    public async Task an_abandoned_command_with_agent_and_root_members_is_ended()
    {
        await using var sibling = await SiblingAsync();
        using var abandon = new CancellationTokenSource();
        var running = Run("sleep 3501 & sudo -n sh -c 'sleep 3502 & sleep 3503'", seconds: 300, ct: abandon.Token);
        await WaitForAsync("sleep 3503");
        foreach (var sleep in Sleeps(3501, 3503)) (await Count(sleep)).ShouldBe(1, $"control: {sleep} runs");

        await abandon.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => running);
        foreach (var sleep in Sleeps(3501, 3503)) await GoneWithin(sleep, TimeSpan.FromSeconds(2));
        await sibling.KeptTheContainerAsync();
    }

    /// <summary>With a tty, sudo's use_pty would put the command in a group of its own, out of the group kill's reach.</summary>
    [Fact]
    public async Task a_command_exec_runs_without_a_tty_and_sudo_stays_in_the_commands_group()
    {
        var run = await Run("tty; echo \"$(cut -d' ' -f5 /proc/$$/stat)\"; sudo -n sh -c 'cut -d\" \" -f5 /proc/$$/stat; id -u'");
        var lines = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(4, Describe(run));
        lines[0].ShouldBe("not a tty");
        lines[3].ShouldBe("0", "control: the second group is root's, under sudo");
        lines[2].ShouldBe(lines[1], "sudo's command left the command's process group");
    }

    // ---- the fixed /etc files, ports ------------------------------------------------------------------------------

    [Fact]
    public async Task sudo_does_not_warn_about_the_host_name_and_the_hostname_bind_is_read_only()
    {
        var run = await Run("sudo -n true; hostname; cat /etc/hostname; getent hosts localhost | head -n 1");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stderr.ShouldBeEmpty("sudo warned (unable to resolve host?)");
        var lines = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[..2].ShouldBe(["localhost", "localhost"]);
        lines[2].ShouldEndWith(" localhost");

        // The bind holds: mounted read-only, and root can neither unmount it nor take it away.
        var mount = await Run("grep -E ' /etc/host(s|name) ' /proc/self/mountinfo | cut -d' ' -f5,6; sudo -n umount /etc/hostname; sudo -n rm -f /etc/hostname");
        mount.Stdout.ShouldContain("/etc/hostname ro,");
        mount.Stdout.ShouldContain("/etc/hosts ro,");
        mount.Stderr.ShouldContain("umount");
        mount.Stderr.ShouldContain("Device or resource busy");
        (await Run("cat /etc/hostname")).Stdout.ShouldBe("localhost\n");
    }

    [Fact]
    public async Task a_dev_server_can_listen_below_1024()
    {
        const string listen = "python3 -c 'import socket; s = socket.create_server((\"127.0.0.1\", 80)); print(\"listening\")'";
        var run = await Run(listen);
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("listening\n");
        // Control: a shared workspace has no such setting, and the same bind is refused.
        var shared = await PodmanFixture.Bash(_runner, PodmanFixture.NewKey(), listen);
        shared.ExitCode.ShouldNotBe(0);
        shared.Stderr.ShouldContain("Permission denied");
    }

    [Fact]
    public async Task apt_and_dpkg_run_under_sudo_in_a_writable_root()
    {
        // A local package (no network) with a file and a postinst, which runs as root under the seccomp profile.
        var run = await Run("""
            set -e
            mkdir -p /tmp/deb/DEBIAN /tmp/deb/usr/share/owprobe && cd /tmp
            echo probe > deb/usr/share/owprobe/file
            printf 'Package: owprobe\nVersion: 1.0\nArchitecture: all\nMaintainer: test <test@example.invalid>\nDescription: test\n' > deb/DEBIAN/control
            printf '#!/bin/sh\nid -u > /var/lib/owprobe-postinst\n' > deb/DEBIAN/postinst && chmod 755 deb/DEBIAN/postinst
            dpkg-deb --root-owner-group --build deb owprobe.deb >/dev/null
            test ! -e /usr/share/owprobe/file
            sudo -n dpkg -i owprobe.deb >/dev/null
            stat -c '%U %n' /usr/share/owprobe/file; cat /var/lib/owprobe-postinst
            sudo -n apt-get remove -y -q owprobe >/dev/null
            test ! -e /usr/share/owprobe/file && echo removed
            """, seconds: 120);
        run.ExitCode.ShouldBe(0, Describe(run));
        run.Stdout.ShouldBe("root /usr/share/owprobe/file\n0\nremoved\n");
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private Task<RunResult> Run(string command, int seconds = 30, CancellationToken ct = default) =>
        PodmanFixture.Bash(_runner, _key, command, seconds, ct: ct);

    private static string Describe(RunResult run) => $"exit {run.ExitCode}\n--- stdout ---\n{run.Stdout}\n--- stderr ---\n{run.Stderr}";

    private static IEnumerable<string> Sleeps(int first, int last) => Enumerable.Range(first, last - first + 1).Select(n => $"sleep {n}");

    /// <summary>How many processes in the workspace's container, the agent's or root's, have exactly this command line.</summary>
    private async Task<int> Count(string commandLine)
    {
        var result = await Run($"pgrep -f '^{commandLine}$' | wc -l");
        result.ExitCode.ShouldBe(0, result.Stderr);
        return int.Parse(result.Stdout.Trim());
    }

    private async Task GoneWithin(string commandLine, TimeSpan within)
    {
        var clock = Stopwatch.StartNew();
        while (await Count(commandLine) > 0)
        {
            clock.Elapsed.ShouldBeLessThan(within, $"{commandLine} outlived the kill");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private async Task WaitForAsync(string commandLine)
    {
        var clock = Stopwatch.StartNew();
        while (await Count(commandLine) == 0)
        {
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), $"{commandLine} never started");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    /// <summary>A second command in the workspace for the length of a test: while it runs, the runner never removes the container.</summary>
    private async Task<Sibling> SiblingAsync()
    {
        var id = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        var sibling = new Sibling(this, id, Run("sleep 60.41; echo done", seconds: 120));
        await WaitForAsync("sleep 60.41");
        return sibling;
    }

    private sealed class Sibling(PrivateProfileTests test, string id, Task<RunResult> running) : IAsyncDisposable
    {
        /// <summary>The container is the one the test began with, and the sibling still runs in it.</summary>
        public async Task KeptTheContainerAsync()
        {
            (await test._runner.Containers.EnsureAsync(test._key, CancellationToken.None)).ShouldBe(id, "the container was removed, which ends everything");
            (await test.Count("sleep 60.41")).ShouldBe(1);
        }

        public async ValueTask DisposeAsync()
        {
            await test.Run("pkill -f '^sleep 60.41$'");
            await running;
        }
    }

    /// <summary>A container of the private set, by hand, with one change: the control for a refusal.</summary>
    private async Task<string> StartControlAsync(Action<CreateContainerParameters> change, string? key = null)
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        var parameters = _runner.Seal.For(key ?? PodmanFixture.NewPrivateKey(), image.Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal)), false, true);
        change(parameters);
        var created = await podman.Docker.Containers.CreateContainerAsync(parameters);
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        return created.ID;
    }

    private async Task<(long Exit, string Stdout, string Stderr)> ExecAsync(string id, string command)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = SealFlags.User,
            Cmd = ["bash", "--noprofile", "--norc", "-c", command],
        }, limit.Token);
        string stdout, stderr;
        using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters(), limit.Token))
            (stdout, stderr) = await stream.ReadOutputToEndAsync(limit.Token);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var inspect = await podman.Docker.Exec.InspectContainerExecAsync(exec.ID, limit.Token);
            if (!inspect.Running) return (inspect.ExitCode ?? -1, stdout, stderr);
            await Task.Delay(50, limit.Token);
        }
        throw new TimeoutException("The exec did not end.");
    }
}
