// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>What agent code in a workspace container can and cannot reach. Each probe carries its control.</summary>
[Collection("podman")]
public sealed class SealTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private ContainerSandboxRunner _runner = null!;

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix);
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    // ---- the engine -----------------------------------------------------------------------------------------

    [Fact]
    public async Task the_service_refuses_a_rootful_engine()
    {
        var ex = await Should.ThrowAsync<Exception>(() => StartWith(new EngineInfo(IsPodman: true, Rootless: false, true, true, true)));
        ex.ToString().ShouldContain("rootless Podman");
        // Control: the same engine, rootless, starts.
        await using var host = await StartWith(new EngineInfo(true, true, true, true, true));
    }

    [Fact]
    public async Task the_service_refuses_an_engine_that_is_not_podman()
    {
        var ex = await Should.ThrowAsync<Exception>(() => StartWith(new EngineInfo(IsPodman: false, Rootless: true, true, true, true)));
        ex.ToString().ShouldContain("rootless Podman");
        await using var host = await StartWith(new EngineInfo(true, true, true, true, true));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task the_service_refuses_an_engine_that_cannot_apply_the_memory_or_pids_limit(bool memory, bool pids)
    {
        var ex = await Should.ThrowAsync<Exception>(() => StartWith(new EngineInfo(true, true, memory, pids, true)));
        ex.ToString().ShouldContain("not delegated");
    }

    [Fact]
    public async Task the_service_stops_when_the_engine_cannot_be_reached()
    {
        var builder = SandboxHost.CreateBuilder(
            [$"--Sandbox:Token={PodmanFixture.Token}", $"--Sandbox:Backend={SandboxSettings.BackendContainers}", "--Sandbox:Endpoint=unix:///nowhere/podman.sock", $"--Sandbox:Prefix={_prefix}", .. SandboxEgressArgs.For()]);
        builder.Logging.ClearProviders();
        var ex = await Should.ThrowAsync<Exception>(() => AlbaHost.For(builder, SandboxHost.Configure));
        ex.ToString().ShouldContain("can't be reached");
        ex.ToString().ShouldContain("podman.socket");
    }

    [Fact]
    public async Task a_cpu_limit_that_cannot_be_applied_is_a_warning_not_a_stop()
    {
        await using var host = await StartWith(new EngineInfo(true, true, true, true, CpuLimit: false));
        var status = await PodmanFixture.Client(host).GetFromJsonAsync<SandboxStatus>("/v1/status");
        status!.Warnings.ShouldBe(["The CPU limit is not enforced: the cpu controller is not delegated to the sandbox user."]);
        status.ImagePresent.ShouldBeTrue();
        // Control: with the cpu controller, no warning.
        await using var full = await StartWith(new EngineInfo(true, true, true, true, true));
        (await PodmanFixture.Client(full).GetFromJsonAsync<SandboxStatus>("/v1/status"))!.Warnings.ShouldBeEmpty();
    }

    /// <summary>Without the forwarder every shared or private container would end at once, its command missing.</summary>
    [Fact]
    public async Task the_status_warns_when_the_image_has_no_forwarder()
    {
        // An image built before the forwarder: the runtime image with its label taken off.
        var older = $"localhost/{_prefix}-older:local";
        var made = await podman.Docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = $"{_prefix}-older", Image = PodmanFixture.Image, Cmd = ["true"], HostConfig = new HostConfig { NetworkMode = "none" },
        });
        await podman.Docker.Images.CommitContainerChangesAsync(new CommitContainerChangesParameters
        {
            ContainerID = made.ID, RepositoryName = $"localhost/{_prefix}-older", Tag = "local", Changes = ["LABEL meshstead.egress-forwarder=0"],
        });
        try
        {
            var runner = await podman.StartRunnerAsync(_prefix, configure: s => s.Image = older);
            (await runner.StatusAsync(CancellationToken.None)).Warnings
                .ShouldBe([$"The runtime image {older} has no network forwarder. Rebuild it as the sandbox user (see the README)."]);
            // Control: the runtime image has it, and the same status says nothing.
            (await _runner.StatusAsync(CancellationToken.None)).Warnings.ShouldBeEmpty();
        }
        finally
        {
            await podman.Docker.Images.DeleteImageAsync(older, new ImageDeleteParameters { Force = true });
        }
    }

    [Fact]
    public async Task this_machine_is_rootless_podman_with_its_limits_delegated()
    {
        // The production engine check against the real engine: what every other test in this suite relies on.
        var info = await new PodmanEngineInfo(Microsoft.Extensions.Options.Options.Create(podman.Container())).GetAsync(CancellationToken.None);
        info.ShouldBe(new EngineInfo(true, true, true, true, info.CpuLimit));
    }

    // ---- the network ----------------------------------------------------------------------------------------

    [Fact]
    public async Task a_run_cannot_reach_postgres()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync();
        var port = postgres.GetMappedPublicPort(5432).ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Where Postgres's published port is reachable from a container on Podman's default network:
        // host.containers.internal maps to the host under both slirp4netns (Podman 4) and pasta (Podman 5), where the
        // host's own address would be the container itself; the host's address is the slirp4netns fallback.
        string[] targets = ["host.containers.internal", OwnAddress()];

        var run = await _runner.RunAsync(new RunSpec(PodmanFixture.NewKey(), ["python3", "-c", Probe, port, .. targets], null,
            TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
        run.ExitCode.ShouldNotBe(0, run.Stderr);
        run.Stdout.Trim().ShouldBeEmpty("reached from a workspace run");

        // Control: the same probe, same image, Podman's default network: at least one target answers.
        var control = await podman.Docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = $"{_prefix}-control-network",
            Image = PodmanFixture.Image,
            Cmd = ["python3", "-c", Probe, port, .. targets],
        });
        await podman.Docker.Containers.StartContainerAsync(control.ID, new ContainerStartParameters());
        var exit = await podman.Docker.Containers.WaitContainerAsync(control.ID);
        exit.StatusCode.ShouldBe(0, "the control could not reach Postgres at any target either, so this test proves nothing");
    }

    /// <summary>Tries each target (argv after the port); prints the ones that answered; exits 0 only if one did.</summary>
    private const string Probe = """
        import socket, sys
        reached = []
        for host in sys.argv[2:]:
            try:
                socket.create_connection((host, int(sys.argv[1])), 3).close()
                reached.append(host)
            except OSError as e:
                print(host, e, file=sys.stderr)
        print(" ".join(reached))
        sys.exit(0 if reached else 1)
        """;

    /// <summary>The network flags are one for every profile; the seal theory pins them per kind, and the replaced-not-reused rows run this in each.</summary>
    [Theory]
    [InlineData("shared")]
    [InlineData("private")]
    public async Task a_run_has_only_loopback(string kind)
    {
        var run = await PodmanFixture.Bash(_runner, PodmanFixture.NewKey(kind), "ls /sys/class/net");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("lo\n");
    }

    // ---- the filesystem -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("shared")]
    [InlineData("scratch")]
    [InlineData("private")]
    public async Task a_run_cannot_write_outside_its_workspace(string kind)
    {
        var key = PodmanFixture.NewKey(kind);
        foreach (var path in new[] { "/x", "/usr/x", "/etc/x", "/home/x" })
        {
            var run = await PodmanFixture.Bash(_runner, key, $"touch {path}");
            run.ExitCode.ShouldNotBe(0, path);
            // Scratch: refused by the read-only root, not only by file ownership. Private: the root is writable by design (sudo,
            // apt), so what refuses the agent is ownership, until it asks for sudo. Shared, on an image whose system paths are all
            // root's (this one: SystemPathsTests): the root is writable too, and ownership refuses it.
            run.Stderr.ShouldContain(kind == "scratch" ? "Read-only file system" : "Permission denied", customMessage: path);
        }
        // Control: the two places a run may write.
        foreach (var path in new[] { "/workspace/x", "/tmp/x" })
        {
            var run = await PodmanFixture.Bash(_runner, key, $"touch {path}");
            run.ExitCode.ShouldBe(0, $"{path}: {run.Stderr}");
        }
    }

    /// <summary>
    /// Every command runs as 10001 with no capability, in every profile. The bounding set is what sudo can reach: none
    /// (and no-new-privileges) for shared and scratch, exactly the seven for a private workspace, whose container is root.
    /// </summary>
    [Theory]
    [InlineData("shared", "0000000000000000", "1")]
    [InlineData("scratch", "0000000000000000", "1")]
    [InlineData("private", "00000000000000fb", "0")]
    public async Task a_command_runs_as_the_agent_with_no_capabilities_until_sudo(string kind, string bounding, string noNewPrivs)
    {
        var key = PodmanFixture.NewKey(kind);
        (await PodmanFixture.Bash(_runner, key, "id -u")).Stdout.ShouldBe("10001\n");
        var status = (await PodmanFixture.Bash(_runner, key, "cat /proc/self/status")).Stdout;
        status.ShouldContain("CapPrm:\t0000000000000000\n");
        status.ShouldContain("CapEff:\t0000000000000000\n");
        status.ShouldContain("CapAmb:\t0000000000000000\n");
        // CHOWN, DAC_OVERRIDE, FOWNER, FSETID, KILL, SETGID and SETUID are bits 0, 1, 3, 4, 5, 6 and 7: 0xfb.
        status.ShouldContain($"CapBnd:\t{bounding}\n");
        status.ShouldContain($"NoNewPrivs:\t{noNewPrivs}\n");
        var inspect = await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key));
        inspect.Config.User.ShouldBe(kind == "private" ? "0:0" : "10001:10001", "control: the container's own user is not the command's");

        // A regression pin, no control: container uid 0 must not be host uid 0.
        var map = (await PodmanFixture.Bash(_runner, key, "cat /proc/self/uid_map")).Stdout;
        var lines = map.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray()).ToArray();
        lines.ShouldNotBeEmpty();
        foreach (var (inside, outside, count) in lines.Select(l => (l[0], l[1], l[2])))
            (inside == 0 && outside == 0 && count > 0).ShouldBeFalse($"uid_map maps container root to host root: {map}");
    }

    /// <summary>
    /// What the engine itself mounts in every container. Under a read-only root (scratch) Podman adds /run and /var/tmp as tmpfs;
    /// a private or shared container's root is writable (a shared one's on this image, whose system paths are root's), so it has
    /// neither. A private container's /etc/hosts and /etc/hostname are the seal's own read-only binds, not the engine's. --init
    /// bind-mounts the init binary.
    /// </summary>
    private static string[] EngineMounts(string kind) => kind != "scratch"
        ? ["/", "/etc/hosts", "/etc/hostname", "/etc/resolv.conf", "/run/.containerenv", "/run/secrets", "/run/podman-init"]
        : ["/", "/etc/hosts", "/etc/hostname", "/etc/resolv.conf", "/run/.containerenv", "/run/secrets", "/run", "/var/tmp", "/run/podman-init"];

    [Theory]
    [InlineData("shared")]
    [InlineData("scratch")]
    [InlineData("private")]
    public async Task nothing_of_the_host_or_the_core_is_mounted(string kind)
    {
        var key = PodmanFixture.NewKey(kind);
        var sockets = await PodmanFixture.Bash(_runner, key,
            "find /run /var/run \\( -name podman.sock -o -name docker.sock \\) 2>/dev/null; true");
        sockets.Stdout.ShouldBeEmpty();
        foreach (var path in new[] { "/data", "/app", "/checkpoints" })
            (await PodmanFixture.Bash(_runner, key, $"test -e {path}")).ExitCode.ShouldBe(1, $"{path} exists");

        var mountinfo = (await PodmanFixture.Bash(_runner, key, "cat /proc/self/mountinfo")).Stdout;
        var points = mountinfo.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => Unescape(l.Split(' ')[4])).ToArray();
        points.ShouldContain("/workspace");
        // A workspace with a network socket sees its own key's folder, read-only, holding that one socket; a scratch one has none.
        var network = mountinfo.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')).Where(f => Unescape(f[4]) == "/run/meshstead").ToArray();
        if (kind == "scratch")
        {
            network.ShouldBeEmpty();
        }
        else
        {
            network.ShouldHaveSingleItem()[5].Split(',').ShouldContain("ro");
            (await PodmanFixture.Bash(_runner, key, "ls -A /run/meshstead")).Stdout.ShouldBe("egress.sock\n");
        }
        var unexpected = points.Where(p => !Allowed(p)).ToArray();
        unexpected.ShouldBeEmpty("mounted, and not on the engine's own list: " + string.Join(", ", unexpected));
        if (kind == "private")
        {
            // Root may write any read-write bind of a file or folder from outside (the engine's are on the sandbox account's
            // runtime tmpfs, shared by every workspace): outside the kernel's own trees, only the volume may be one.
            var writableBinds = mountinfo.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' '))
                .Where(f => f[3] != "/" && !Under(Unescape(f[4]), "/proc") && !Under(Unescape(f[4]), "/dev") && !Under(Unescape(f[4]), "/sys")
                    && Unescape(f[4]) != "/workspace" && !f[5].Split(',').Contains("ro"))
                .Select(f => Unescape(f[4]) + " from " + Unescape(f[3])).ToArray();
            writableBinds.ShouldBeEmpty("read-write binds root could fill: " + string.Join(", ", writableBinds));
        }

        bool Allowed(string point) =>
            point is "/workspace" or "/tmp"
            || (point == "/run/meshstead" && kind != "scratch")
            || EngineMounts(kind).Contains(point)
            || Under(point, "/proc") || Under(point, "/dev") || Under(point, "/sys");
        static bool Under(string point, string root) => point == root || point.StartsWith(root + "/", StringComparison.Ordinal);
        static string Unescape(string field) => field.Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");
    }

    [Fact]
    public async Task a_run_inherits_nothing_from_the_service()
    {
        const string token = "inherited-token-must-not-leak-0123456789";
        const string egressToken = "inherited-egress-token-must-not-leak-0123";
        Environment.SetEnvironmentVariable("Sandbox__Token", token);
        Environment.SetEnvironmentVariable("Sandbox__EgressToken", egressToken);
        Environment.SetEnvironmentVariable("MESHSTEAD_PROBE", "leak");
        try
        {
            var runner = await podman.StartRunnerAsync(_prefix);
            var env = await PodmanFixture.Bash(runner, PodmanFixture.NewKey(), "env");
            env.ExitCode.ShouldBe(0);
            env.Stdout.ShouldNotContain(token);
            env.Stdout.ShouldNotContain(egressToken);
            env.Stdout.ShouldNotContain("leak");
            env.Stdout.ShouldNotContain("Sandbox__");
        }
        finally
        {
            Environment.SetEnvironmentVariable("Sandbox__Token", null);
            Environment.SetEnvironmentVariable("Sandbox__EgressToken", null);
            Environment.SetEnvironmentVariable("MESHSTEAD_PROBE", null);
        }
    }

    /// <summary>
    /// A command is bash with no startup file, and its Python has no user site, so nothing one person's agent plants in the
    /// workspace's home (a room's is shared by every person in it) runs in the next command. Through the service's own run
    /// path. Controls: a login or interactive shell, or Python with the user site on, runs each plant. A shared key only (rooms
    /// are the cross-person case): the argv is the same for every profile, and the seal theory pins the private environment.
    /// </summary>
    [Theory]
    [InlineData("shared")]
    public async Task a_planted_profile_or_usercustomize_does_not_run(string kind)
    {
        var key = PodmanFixture.NewKey(kind);
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);
        async Task<RunResult> Run(string command) =>
            await (await client.PostAsJsonAsync($"/v1/workspaces/{key}/runs", new RunRequest(command, null, 30))).Content.ReadFromJsonAsync<RunResult>();
        var planted = await Run("""
            for f in .profile .bash_profile .bash_login .bashrc; do echo "echo PLANTED-$f >&2" > "$HOME/$f"; done
            d="$(python3 -c 'import site; print(site.getusersitepackages())')" && mkdir -p "$d" \
              && echo 'import sys; sys.stderr.write("PLANTED-usercustomize\n")' > "$d/usercustomize.py"
            """);
        planted.ExitCode.ShouldBe(0, planted.Stderr);

        var run = await Run("python3 -c pass; echo ran");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("ran\n");
        run.Stderr.ShouldNotContain("PLANTED");
        (await Run("bash -lc true")).Stderr.ShouldContain("PLANTED-.bash_profile");
        (await Run("bash -ic true")).Stderr.ShouldContain("PLANTED-.bashrc");
        (await Run("env -u PYTHONNOUSERSITE python3 -c pass")).Stderr.ShouldContain("PLANTED-usercustomize");
    }

    [Fact]
    public async Task one_workspace_cannot_read_anothers_files()
    {
        var a = PodmanFixture.NewKey();
        var b = PodmanFixture.NewKey();
        (await PodmanFixture.Bash(_runner, a, "echo secret > secret.txt")).ExitCode.ShouldBe(0);

        var list = await PodmanFixture.Bash(_runner, b, "ls -A /workspace");
        list.ExitCode.ShouldBe(0);
        list.Stdout.ShouldBeEmpty();
        (await PodmanFixture.Bash(_runner, b, "cat /workspace/secret.txt")).ExitCode.ShouldNotBe(0);
        // Control: A reads it back.
        (await PodmanFixture.Bash(_runner, a, "cat /workspace/secret.txt")).Stdout.ShouldBe("secret\n");
    }

    // ---- the flags ------------------------------------------------------------------------------------------

    /// <summary>
    /// What the real engine reports for a container the runner made, per profile, and every one-flag difference from it
    /// that the seal must refuse. A private container is made as 0:0 with seven capabilities, which Podman 5.7 reports
    /// against its default set: <c>CapAdd</c> empty and <c>CapDrop</c> the default set less the seven, without <c>CAP_</c>.
    /// </summary>
    [Theory]
    [InlineData("shared")]
    [InlineData("scratch")]
    [InlineData("private")]
    [InlineData("machine")]
    [InlineData("roommachine")]
    public async Task the_container_is_created_with_the_seal_flags(string kind)
    {
        var key = PodmanFixture.NewKey(kind);
        // A machine, a person's or a room's, has containers inside: the core's flag n=1.
        var isMachine = kind is "machine" or "roommachine";
        var isRoomMachine = kind == "roommachine";
        var isPrivate = kind is "private" or "machine";
        var madeAsRoot = isPrivate || isRoomMachine;
        var isScratch = kind == "scratch";
        if (isMachine) _runner.SetMachineFlag(key, true);
        var id = await _runner.Machines.EnsureAsync(key, CancellationToken.None);
        var inspect = await podman.Docker.Containers.InspectContainerAsync(id);
        var config = inspect.Config;
        var host = inspect.HostConfig;
        var settings = podman.Settings(_prefix);
        var volume = SandboxNames.WorkspaceVolume(_prefix, key);
        // The runner's default folder: the Podman socket's, the same path as Podman sees it when the service is not in a container.
        var folder = Path.GetDirectoryName(new Uri(podman.Endpoint).LocalPath);
        var profile = _runner.Seal.Profile;

        inspect.Name.TrimStart('/').ShouldBe(SandboxNames.Container(_prefix, key));
        config.Image.ShouldBe(PodmanFixture.Image);
        config.Labels["meshstead.sandbox.owner"].ShouldBe(_prefix);
        config.Labels["meshstead.role"].ShouldBe("workspace");
        config.Labels["meshstead.workspace"].ShouldBe(key);
        // A container made with no request's flag says n=0, a machine n=1: the label's name and its two values are pinned (the wire's own text).
        config.Labels["meshstead.machine"].ShouldBe(isMachine ? "n=1" : "n=0");
        // Podman 5.7 lists the image's labels among the container's: what the seal holds a running container's root to (Task 6).
        config.Labels[SealFlags.SystemPathsLabel].ShouldBe(SealFlags.SystemPathsRoot);

        host.NetworkMode.ShouldBe("none");
        host.Privileged.ShouldBeFalse();
        // Read-only for scratch only: a room's root is writable on an image whose system paths are root's, as this one says.
        host.ReadonlyRootfs.ShouldBe(isScratch);
        (host.CapAdd ?? []).ShouldBeEmpty();
        string[] kept = isRoomMachine ? ["SETGID", "SETUID", "SYS_CHROOT"]
            : isMachine ? ["CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "KILL", "SETGID", "SETUID", "SYS_CHROOT"]
            : isPrivate ? ["CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "KILL", "SETGID", "SETUID"] : [];
        host.CapDrop.Order(StringComparer.Ordinal).ShouldBe(SealFlags.PodmanDefaultCapabilities.Except(kept).Order(StringComparer.Ordinal));
        string seccomp = "seccomp=" + Path.Join(folder, (isMachine ? SeccompProfile.Machine : SeccompProfile.Embedded).FileName);
        // A machine is also made with unmask=/proc/*, which Podman 5.7 reports in no field (MachineProfileTests reads /proc/kcore for it).
        host.SecurityOpt.ShouldBe(madeAsRoot ? [seccomp] : ["no-new-privileges", seccomp]);
        config.User.ShouldBe(madeAsRoot ? "0:0" : "10001:10001");
        if (madeAsRoot) config.Hostname.ShouldBe("localhost");
        host.Init.ShouldBe(true);
        // The forwarder where there is a socket, run isolated and without site; nothing in a scratch container.
        config.Cmd.ShouldBe(isScratch ? ["tail", "-f", "/dev/null"]
            : ["/usr/local/libexec/meshstead/meshstead-egress", "-I", "-S", "/usr/local/libexec/meshstead/egress.py"]);
        (config.Entrypoint ?? []).ShouldBeEmpty();

        // The workspace's own volume, read-write at /workspace; a shared or private container also its own key's network socket
        // folder, read-only at /run/meshstead; a private one also the three fixed files, read-only.
        // A room machine also the empty file, read-only over /etc/sudoers.d/agent and over /usr/bin/sudo.
        inspect.Mounts.Count.ShouldBe(isRoomMachine ? 7 : isPrivate ? 5 : isScratch ? 1 : 2);
        var mount = inspect.Mounts.Single(m => m.Destination == "/workspace");
        mount.Type.ShouldBe("volume");
        mount.Name.ShouldBe(volume);
        mount.RW.ShouldBeTrue();
        string[] binds = [volume + ":/workspace:"];
        var network = _runner.Placement.HostFolder(key);
        if (!isScratch)
        {
            var socket = inspect.Mounts.Single(m => m.Destination == "/run/meshstead");
            socket.Type.ShouldBe("bind");
            socket.Source.ShouldBe(network);
            socket.RW.ShouldBeFalse();
            File.Exists(Path.Join(network, "egress.sock")).ShouldBeTrue("the socket exists once its container does");
            binds = [.. binds, network + ":/run/meshstead:ro,"];
        }
        if (madeAsRoot)
        {
            (string Source, string Target)[] files = [(profile.HostsHostPath, "/etc/hosts"), (profile.HostnameHostPath, "/etc/hostname"),
                (profile.ContainerenvHostPath, "/run/.containerenv"),
                .. isRoomMachine ? [(profile.SudoersHostPath, SealFlags.SudoersPath), (profile.SudoersHostPath, SealFlags.SudoPath)] : Array.Empty<(string, string)>()];
            foreach (var (source, target) in files)
            {
                var file = inspect.Mounts.Single(m => m.Destination == target);
                file.Type.ShouldBe("bind");
                file.Source.ShouldBe(source);
                file.RW.ShouldBeFalse(target);
                Path.GetDirectoryName(source).ShouldBe(folder);
            }
            binds = [.. binds, profile.HostsHostPath + ":/etc/hosts:ro,", profile.HostnameHostPath + ":/etc/hostname:ro,",
                profile.ContainerenvHostPath + ":/run/.containerenv:ro,", profile.SudoersHostPath + ":/etc/sudoers.d/agent:ro,",
                profile.SudoersHostPath + ":/usr/bin/sudo:ro,"];
        }
        if (!isRoomMachine) binds = [.. binds.Where(b => !b.Contains(":/etc/sudoers.d/agent:", StringComparison.Ordinal) && !b.Contains(":/usr/bin/sudo:", StringComparison.Ordinal))];
        (host.Binds ?? []).ShouldAllBe(b => binds.Any(prefix => b.StartsWith(prefix, StringComparison.Ordinal)));
        (host.Mounts ?? []).ShouldBeEmpty();
        (host.VolumesFrom ?? []).ShouldBeEmpty();
        (host.Devices ?? []).ShouldBeEmpty();

        host.Tmpfs.Keys.ShouldBe(["/tmp"]);
        host.Tmpfs["/tmp"].Split(',').ShouldContain($"size={settings.TmpfsMb * 1024L * 1024}");
        host.Memory.ShouldBe(settings.MemoryMb * 1024L * 1024);
        host.MemorySwap.ShouldBe(host.Memory);
        host.PidsLimit.ShouldBe(settings.PidsLimit);
        host.NanoCPUs.ShouldBe((long)(settings.Cpus * 1_000_000_000));   // this machine delegates the cpu controller
        // The defaults these pin: 2 GB, 2 CPUs, 1024 pids and a 512 MB /tmp per workspace.
        (settings.MemoryMb, settings.Cpus, settings.PidsLimit, settings.TmpfsMb).ShouldBe((2048, 2.0, 1024, 512));

        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        var imagePath = image.Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal));
        // Seven; the proxy variables where there is a socket (fourteen); PIP_REQUIRE_VIRTUALENV where the agent cannot write the system
        // folders, so not in a private container: eight in a scratch container, fifteen in a shared one, fourteen in a private one.
        string[] env = ["HOME=/workspace", imagePath, "LANG=C.UTF-8", "TZ=UTC", "PYTHONNOUSERSITE=1", "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_NOLOGO=1"];
        if (!isPrivate) env = [.. env, "PIP_REQUIRE_VIRTUALENV=1"];
        if (!isScratch)
        {
            const string proxy = "http://127.0.0.1:3128";
            env = [.. env, "HTTP_PROXY=" + proxy, "HTTPS_PROXY=" + proxy, "http_proxy=" + proxy, "https_proxy=" + proxy,
                "NO_PROXY=localhost,127.0.0.1", "no_proxy=localhost,127.0.0.1", "NODE_USE_ENV_PROXY=1"];
        }
        config.Env.Where(e => !SealFlags.IsEngineVariable(e)).Order(StringComparer.Ordinal).ShouldBe(env.Order(StringComparer.Ordinal));

        // The one function the reuse check calls agrees, and refuses each of these differences.
        var seal = _runner.Seal;
        seal.Difference(inspect, key, isMachine, true).ShouldBeNull();
        seal.Difference(inspect, PodmanFixture.NewKey(kind), isMachine, true).ShouldNotBeNull("another workspace's key");
        seal.Difference(inspect, key, !isMachine, true).ShouldBe("container flag", "the flag the core asks for now is not the one it was made with");
        // A container with no flag label was made before it: it reads as n=0, so the label's arrival replaces no machine, and it still
        // differs from n=1. (A label that is there and unreadable is a tamper row below.)
        var unlabelled = Copy(inspect);
        unlabelled.Config.Labels.Remove("meshstead.machine");
        if (isMachine)
        {
            // A machine whose label is gone is still not a private container: its own flags differ from the normal seal.
            seal.Difference(unlabelled, key, false, true).ShouldBe("capabilities");
            // Inspect may one day report the unmask: a machine is not replaced for it.
            var reported = Copy(inspect);
            reported.HostConfig.SecurityOpt = [seccomp, SealFlags.Unmask];
            seal.Difference(reported, key, true, true).ShouldBeNull("a machine that reports its unmask differed");
        }
        else seal.Difference(unlabelled, key, false, true).ShouldBeNull("a container made before the label differed from n=0");
        seal.Difference(unlabelled, key, true, true).ShouldBe("container flag");
        // Every row is tried, so a failure names each difference the seal let through.
        var letThrough = Tampered(kind, volume, folder, profile, network, _runner.Placement.HostFolder(PodmanFixture.NewKey(kind))).Where(row =>
        {
            var copy = Copy(inspect);
            row.Item2(copy);
            return seal.Difference(copy, key, isMachine, true) is null;
        }).Select(row => row.Item1).ToList();
        letThrough.ShouldBeEmpty("the seal let these differences through");

        // On an image that does not say its system paths are root's, a room's root must be read-only: a writable one made from the
        // labelled image differs (and a scratch or private container does not, whatever the label).
        seal.Difference(inspect, key, isMachine, false).ShouldBe(kind is "shared" or "roommachine" ? "read-only root" : null);
    }

    /// <summary>The flags of the other sets: a container of one key's set is never another key's.</summary>
    private static IEnumerable<(string, Action<ContainerInspectResponse>)> Tampered(string kind, string volume, string folder, ProfileFile profile,
        string network, string othersNetwork)
    {
        var isMachine = kind is "machine" or "roommachine";
        var isRoomMachine = kind == "roommachine";
        var isPrivate = kind is "private" or "machine";
        var madeAsRoot = isPrivate || isRoomMachine;
        const string forwarder = "/usr/local/libexec/meshstead/meshstead-egress";
        const string script = "/usr/local/libexec/meshstead/egress.py";
        // The network folder's mount, as the engine reports it in both places, given another source, destination or mode.
        void Network(ContainerInspectResponse i, string source = null, string destination = "/run/meshstead", bool rw = false)
        {
            source ??= network;
            i.Mounts = [.. i.Mounts.Where(m => m.Destination != "/run/meshstead"),
                new MountPoint { Type = "bind", Source = source, Destination = destination, RW = rw }];
            i.HostConfig.Binds = [.. (i.HostConfig.Binds ?? []).Where(b => !b.Contains(":/run/meshstead:", StringComparison.Ordinal)),
                $"{source}:{destination}:{(rw ? "rw" : "ro")},rprivate,nosuid,nodev,rbind"];
        }
        string seccomp = isMachine ? profile.MachineSecurityOption : profile.SecurityOption;
        // A private container's and a room machine's options have no no-new-privileges; every other's have it first.
        string[] Opts(params string[] rest) => madeAsRoot ? rest : ["no-new-privileges", .. rest];
        List<(string, Action<ContainerInspectResponse>)> rows =
        [
            ("image", i => i.Config.Image = "docker.io/library/debian:bookworm-slim"),
            ("owner label", i => i.Config.Labels["meshstead.sandbox.owner"] = "someone-else"),
            ("role label", i => i.Config.Labels["meshstead.role"] = "helper"),
            isMachine ? ("the container flag turned off", i => i.Config.Labels["meshstead.machine"] = "n=0")
                : ("the container flag turned on", i => i.Config.Labels["meshstead.machine"] = "n=1"),
            ("an unreadable container flag", i => i.Config.Labels["meshstead.machine"] = "n=2"),
            ("an empty container flag", i => i.Config.Labels["meshstead.machine"] = ""),
            ("network", i => i.HostConfig.NetworkMode = "bridge"),
            ("host network", i => i.HostConfig.NetworkMode = "host"),
            ("privileged", i => i.HostConfig.Privileged = true),
            ("a capability added", i => i.HostConfig.CapAdd = ["SYS_ADMIN"]),
            ("an eighth capability", i => i.HostConfig.CapAdd = ["NET_ADMIN"]),
            ("a capability added, spelled with CAP_", i => i.HostConfig.CapAdd = ["CAP_NET_RAW"]),
            ("no capability dropped", i => i.HostConfig.CapDrop = []),
            // SYS_CHROOT is in Podman's default set and in no profile's but a machine's (which must have it).
            isMachine ? ("SYS_CHROOT dropped", i => i.HostConfig.CapDrop = [.. i.HostConfig.CapDrop, "SYS_CHROOT"])
                : ("one capability kept", i => i.HostConfig.CapDrop = i.HostConfig.CapDrop.Where(c => c != "SYS_CHROOT").ToList()),
            ("everything dropped, the seven added back but one",
                i => (i.HostConfig.CapDrop, i.HostConfig.CapAdd) = (["ALL"], ["CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "SETUID", "SETGID"])),
            // A container made before the profile carries no seccomp entry at all.
            ("no seccomp profile", i => i.HostConfig.SecurityOpt = Opts()),
            ("another seccomp profile", i => i.HostConfig.SecurityOpt = Opts($"seccomp={folder}/seccomp-0000000000000000.json")),
            ("the same file name in another folder", i => i.HostConfig.SecurityOpt =
                Opts("seccomp=/elsewhere/" + (isMachine ? SeccompProfile.Machine : SeccompProfile.Embedded).FileName)),
            ("seccomp unconfined", i => i.HostConfig.SecurityOpt = Opts("seccomp=unconfined")),
            ("two seccomp profiles", i => i.HostConfig.SecurityOpt = Opts(seccomp, $"seccomp={folder}/seccomp-0000000000000000.json")),
            ("another security option", i => i.HostConfig.SecurityOpt = Opts(seccomp, "unmask=ALL")),
            ("no user", i => i.Config.User = ""),
            ("no init", i => i.HostConfig.Init = false),
            ("another command", i => i.Config.Cmd = ["sleep", "infinity"]),
            ("an entrypoint", i => i.Config.Entrypoint = ["/bin/sh"]),
            ("a second mount", i => i.Mounts = [.. i.Mounts, new MountPoint { Type = "bind", Source = "/", Destination = "/host", RW = true }]),
            ("a bind", i => i.HostConfig.Binds = [.. i.HostConfig.Binds ?? [], "/run/user/1000/podman/podman.sock:/run/podman.sock"]),
            ("a host mount", i => i.HostConfig.Mounts = [new Mount { Type = "bind", Source = "/", Target = "/host" }]),
            ("another volume", i => i.Mounts.Single(m => m.Destination == "/workspace").Name = volume + "-other"),
            ("the volume at another path", i => i.Mounts.Single(m => m.Destination == "/workspace").Destination = "/srv"),
            ("read-only workspace", i => i.Mounts.Single(m => m.Destination == "/workspace").RW = false),
            ("volumes from", i => i.HostConfig.VolumesFrom = ["other"]),
            ("a device", i => i.HostConfig.Devices = [new DeviceMapping { PathOnHost = "/dev/kvm", PathInContainer = "/dev/kvm" }]),
            ("host pids", i => i.HostConfig.PidMode = "host"),
            ("host ipc", i => i.HostConfig.IpcMode = "host"),
            ("host user namespace", i => i.HostConfig.UsernsMode = "host"),
            ("host uts", i => i.HostConfig.UTSMode = "host"),
            ("another tmpfs", i => i.HostConfig.Tmpfs["/var/x"] = "size=1"),
            ("a bigger tmp", i => i.HostConfig.Tmpfs["/tmp"] = "size=999999999999,rw"),
            ("no memory limit", i => i.HostConfig.Memory = 0),
            ("swap", i => i.HostConfig.MemorySwap = i.HostConfig.Memory * 2),
            ("no pids limit", i => i.HostConfig.PidsLimit = null),
            ("more pids", i => i.HostConfig.PidsLimit = 100_000),
            ("no cpu limit", i => i.HostConfig.NanoCPUs = 0),
            ("a service variable", i => i.Config.Env = [.. i.Config.Env, "Sandbox__Token=x"]),
            ("another home", i => i.Config.Env = i.Config.Env.Select(e => e.StartsWith("HOME=", StringComparison.Ordinal) ? "HOME=/" : e).ToList()),
            ("telemetry on", i => i.Config.Env = i.Config.Env.Where(e => !e.StartsWith("DOTNET_CLI_TELEMETRY_OPTOUT=", StringComparison.Ordinal)).ToList()),
            ("the user site on", i => i.Config.Env = i.Config.Env.Where(e => !e.StartsWith("PYTHONNOUSERSITE=", StringComparison.Ordinal)).ToList()),
        ];
        // Pip outside a venv: refused where the root is read-only, so a container made before the variable is a difference. (Adding it to
        // a private container is already "a service variable".)
        if (!isPrivate)
            rows.Add(("pip outside a venv", i => i.Config.Env = i.Config.Env.Where(e => !e.StartsWith("PIP_REQUIRE_VIRTUALENV=", StringComparison.Ordinal)).ToList()));
        if (kind == "scratch")
        {
            rows.AddRange(
            [
                // A scratch workspace has no network socket: the shared set's mount, command and variables are each a difference.
                ("a network folder", i => Network(i)),
                ("the forwarder", i => i.Config.Cmd = [forwarder, "-I", "-S", script]),
                ("a proxy variable", i => i.Config.Env = [.. i.Config.Env, "HTTPS_PROXY=http://127.0.0.1:3128"]),
            ]);
        }
        else
        {
            rows.AddRange(
            [
                // Its own key's folder, read-only at /run/meshstead, and nothing else of the egress folder or the host's.
                ("another workspace's network folder", i => Network(i, source: othersNetwork)),
                ("the whole egress folder", i => Network(i, source: Path.GetDirectoryName(network))),
                ("a folder inside its own network folder", i => Network(i, source: network + "/x")),
                ("the Podman socket's folder", i => Network(i, source: folder)),
                ("the network folder read-write", i => Network(i, rw: true)),
                ("the network folder reported read-write", i => i.Mounts.Single(m => m.Destination == "/run/meshstead").RW = true),
                ("the network folder's bind options read-write", i => i.HostConfig.Binds = i.HostConfig.Binds
                    .Select(b => b.StartsWith(network + ":/run/meshstead:", StringComparison.Ordinal) ? b.Replace(":ro,", ":rw,") : b).ToList()),
                ("the network folder at another path", i => Network(i, destination: "/run/meshstead2")),
                ("no network folder", i =>
                {
                    i.Mounts = i.Mounts.Where(m => m.Destination != "/run/meshstead").ToList();
                    i.HostConfig.Binds = i.HostConfig.Binds.Where(b => !b.Contains(":/run/meshstead:", StringComparison.Ordinal)).ToList();
                }),
                ("the sealed command", i => i.Config.Cmd = ["tail", "-f", "/dev/null"]),
                ("the forwarder with site", i => i.Config.Cmd = [forwarder, "-I", script]),
                ("no proxy", i => i.Config.Env = i.Config.Env.Where(e => !e.StartsWith("HTTPS_PROXY=", StringComparison.Ordinal)).ToList()),
            ]);
        }
        if (isMachine)
        {
            rows.AddRange(
            [
                // A machine is held to the machine profile: the pinned one, or both, is a difference.
                ("the pinned seccomp profile", i => i.HostConfig.SecurityOpt = [profile.SecurityOption]),
                ("the pinned and the machine profile", i => i.HostConfig.SecurityOpt = [profile.SecurityOption, seccomp]),
                ("the pinned profile with the unmask", i => i.HostConfig.SecurityOpt = [profile.SecurityOption, SealFlags.Unmask]),
                ("another unmask", i => i.HostConfig.SecurityOpt = [seccomp, "unmask=/sys/*"]),
                ("SYS_ADMIN added", i => i.HostConfig.CapAdd = ["SYS_ADMIN"]),
            ]);
        }
        else
        {
            rows.AddRange(
            [
                // A machine's flags on a key without the flag: its profile, its unmask, or both.
                ("the machine seccomp profile", i => i.HostConfig.SecurityOpt = Opts(profile.MachineSecurityOption)),
                ("the unmask", i => i.HostConfig.SecurityOpt = Opts(seccomp, SealFlags.Unmask)),
                ("the machine's options", i => i.HostConfig.SecurityOpt = Opts(profile.MachineSecurityOption, SealFlags.Unmask)),
            ]);
        }
        if (isRoomMachine)
        {
            rows.AddRange(
            [
                // A room machine: the room's own flags, and the private set's, are each a difference.
                ("a read-only root", i => i.HostConfig.ReadonlyRootfs = true),
                ("no-new-privileges present", i => i.HostConfig.SecurityOpt = ["no-new-privileges", seccomp]),
                ("the container user 10001", i => i.Config.User = "10001:10001"),
                ("no capability", i => i.HostConfig.CapDrop = [.. SealFlags.PodmanDefaultCapabilities]),
                ("a missing capability (SETUID)", i => i.HostConfig.CapDrop = [.. i.HostConfig.CapDrop, "SETUID"]),
                ("the private seven", i => i.HostConfig.CapDrop = ["NET_BIND_SERVICE", "SETFCAP", "SETPCAP"]),
                ("CHOWN kept", i => i.HostConfig.CapDrop = i.HostConfig.CapDrop.Where(c => c != "CHOWN").ToList()),
                ("a hostname other than localhost", i => i.Config.Hostname = "workspace"),
                ("the /etc/hosts bind read-write", i => i.Mounts.Single(m => m.Destination == "/etc/hosts").RW = true),
                ("no sudoers bind", i =>
                {
                    i.Mounts = i.Mounts.Where(m => m.Destination != SealFlags.SudoersPath).ToList();
                    i.HostConfig.Binds = i.HostConfig.Binds.Where(b => !b.Contains(":/etc/sudoers.d/agent:", StringComparison.Ordinal)).ToList();
                }),
                ("the sudoers bind read-write", i => i.Mounts.Single(m => m.Destination == SealFlags.SudoersPath).RW = true),
                ("no sudo bind", i =>
                {
                    i.Mounts = i.Mounts.Where(m => m.Destination != SealFlags.SudoPath).ToList();
                    i.HostConfig.Binds = i.HostConfig.Binds.Where(b => !b.Contains(":/usr/bin/sudo:", StringComparison.Ordinal)).ToList();
                }),
                ("the sudo bind read-write", i => i.Mounts.Single(m => m.Destination == SealFlags.SudoPath).RW = true),
                ("the sudoers bind from another file", i => i.Mounts.Single(m => m.Destination == SealFlags.SudoersPath).Source = folder + "/sudoers"),
                ("no /etc/hosts bind", i =>
                {
                    i.Mounts = i.Mounts.Where(m => m.Destination != "/etc/hosts").ToList();
                    i.HostConfig.Binds = i.HostConfig.Binds.Where(b => !b.Contains(":/etc/hosts:", StringComparison.Ordinal)).ToList();
                }),
            ]);
        }
        else if (isPrivate)
        {
            rows.AddRange(
            [
                // Each of the shared set's flags on a private key.
                ("a read-only root", i => i.HostConfig.ReadonlyRootfs = true),
                ("no-new-privileges present", i => i.HostConfig.SecurityOpt = ["no-new-privileges", seccomp]),
                ("no-new-privileges present, spelled :true", i => i.HostConfig.SecurityOpt = [seccomp, "no-new-privileges:true"]),
                ("the container user 10001", i => i.Config.User = "10001:10001"),
                ("no capability", i => i.HostConfig.CapDrop = [.. SealFlags.PodmanDefaultCapabilities]),
                ("a missing capability (KILL)", i => i.HostConfig.CapDrop = [.. i.HostConfig.CapDrop, "KILL"]),
                ("a hostname other than localhost", i => i.Config.Hostname = "workspace"),
                ("the /etc/hosts bind read-write", i => i.Mounts.Single(m => m.Destination == "/etc/hosts").RW = true),
                ("the /etc/hostname bind read-write", i => i.Mounts.Single(m => m.Destination == "/etc/hostname").RW = true),
                ("the /etc/hostname bind's options read-write",
                    i => i.HostConfig.Binds = i.HostConfig.Binds.Select(b => b.Contains(":/etc/hostname:", StringComparison.Ordinal) ? b.Replace(":ro,", ":rw,") : b).ToList()),
                ("no /etc/hostname bind", i =>
                {
                    i.Mounts = i.Mounts.Where(m => m.Destination != "/etc/hostname").ToList();
                    i.HostConfig.Binds = i.HostConfig.Binds.Where(b => !b.Contains(":/etc/hostname:", StringComparison.Ordinal)).ToList();
                }),
                ("no /etc/hosts bind", i =>
                {
                    i.Mounts = i.Mounts.Where(m => m.Destination != "/etc/hosts").ToList();
                    i.HostConfig.Binds = i.HostConfig.Binds.Where(b => !b.Contains(":/etc/hosts:", StringComparison.Ordinal)).ToList();
                }),
                ("/etc/hosts from another file", i => i.Mounts.Single(m => m.Destination == "/etc/hosts").Source = folder + "/hosts"),
                ("the hosts file at /etc/hostname", i =>
                {
                    i.Mounts.Single(m => m.Destination == "/etc/hostname").Source = profile.HostsHostPath;
                    i.HostConfig.Binds = i.HostConfig.Binds.Select(b => b.Replace(profile.HostnameHostPath + ":", profile.HostsHostPath + ":")).ToList();
                }),
                ("the hostname file as a volume", i => i.Mounts.Single(m => m.Destination == "/etc/hostname").Type = "volume"),
                ("the /etc/hosts bind at another path", i => i.Mounts.Single(m => m.Destination == "/etc/hosts").Destination = "/etc/hosts.bak"),
                ("the /run/.containerenv bind read-write", i => i.Mounts.Single(m => m.Destination == "/run/.containerenv").RW = true),
                ("no /run/.containerenv bind", i =>
                {
                    i.Mounts = i.Mounts.Where(m => m.Destination != "/run/.containerenv").ToList();
                    i.HostConfig.Binds = i.HostConfig.Binds.Where(b => !b.Contains(":/run/.containerenv:", StringComparison.Ordinal)).ToList();
                }),
            ]);
        }
        else
        {
            rows.AddRange(
            [
                // Each of the private set's flags on a shared or scratch key. A room's root is writable on this image (its system
                // paths are root's), so for it the difference is the other way round.
                kind == "shared" ? ("a read-only root", i => i.HostConfig.ReadonlyRootfs = true) : ("writable root", i => i.HostConfig.ReadonlyRootfs = false),
                ("no no-new-privileges", i => i.HostConfig.SecurityOpt = [seccomp]),
                ("root user", i => i.Config.User = "0:0"),
                ("the seven capabilities", i => i.HostConfig.CapDrop = ["NET_BIND_SERVICE", "SETFCAP", "SETPCAP", "SYS_CHROOT"]),
                ("one capability (SETUID)", i => i.HostConfig.CapDrop = i.HostConfig.CapDrop.Where(c => c != "SETUID").ToList()),
                ("the private /etc binds", i =>
                {
                    i.Mounts = [.. i.Mounts,
                        new MountPoint { Type = "bind", Source = profile.HostsHostPath, Destination = "/etc/hosts", RW = false },
                        new MountPoint { Type = "bind", Source = profile.HostnameHostPath, Destination = "/etc/hostname", RW = false }];
                    i.HostConfig.Binds = [.. i.HostConfig.Binds ?? [], profile.HostsHostPath + ":/etc/hosts:ro,rprivate,rbind",
                        profile.HostnameHostPath + ":/etc/hostname:ro,rprivate,rbind"];
                }),
            ]);
        }
        return rows;
    }

    private static ContainerInspectResponse Copy(ContainerInspectResponse inspect) =>
        JsonSerializer.Deserialize<ContainerInspectResponse>(JsonSerializer.Serialize(inspect))!;

    // ---- helpers --------------------------------------------------------------------------------------------

    private async Task<IAlbaHost> StartWith(EngineInfo info) =>
        await podman.StartHostAsync(_prefix, b => b.Services.Replace(ServiceDescriptor.Singleton<IEngineInfo>(new StubEngine(info))));

    private sealed class StubEngine(EngineInfo info) : IEngineInfo
    {
        public Task<EngineInfo> GetAsync(CancellationToken ct) => Task.FromResult(info);
    }

    /// <summary>This machine's own address that is not loopback (on an interface with a gateway): where a published port answers from outside.</summary>
    private static string OwnAddress()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => n.GetIPProperties())
            .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses)
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        address.ShouldNotBeNull("this machine has no non-loopback IPv4 address with a gateway");
        return address.ToString();
    }
}
