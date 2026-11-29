// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The pinned seccomp profile on real rootless Podman: the service writes it at start into the folder it shares with
/// Podman, every workspace container and checkpoint helper is created under it, a wrong host path fails with a message
/// that names it, and code in a workspace can no longer make a user namespace or use the kernel keyring. Unless a test
/// says otherwise, its runner writes the profile into a fresh <c>mstest-</c> temp folder of its own.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class ProfileTests(PodmanFixture podman) : IAsyncLifetime
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly string _prefix = podman.NewPrefix();
    private readonly List<string> _folders = [];

    private static string FileName => SeccompProfile.Embedded.FileName;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await podman.RemoveAllAsync(_prefix);
        foreach (var folder in _folders)
        {
            File.SetUnixFileMode(folder, OwnerAll);
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- where the profile is written -----------------------------------------------------------------------

    [Fact]
    public async Task the_profile_is_written_at_start_under_its_hashed_name()
    {
        var folder = NewFolder();
        var runner = await Start(folder);

        var path = Path.Join(folder, FileName);
        File.ReadAllBytes(path).ShouldBe(SeccompProfile.Embedded.Bytes.ToArray());
        File.GetUnixFileMode(path).ShouldBe(OwnerOnly);
        // Beside it, the machine profile (a machine's, Task 4 of the agent-machine plan), as only Podman reads it too.
        var machine = Path.Join(folder, SeccompProfile.Machine.FileName);
        runner.Seal.Profile.MachineHostPath.ShouldBe(machine);
        File.ReadAllBytes(machine).ShouldBe(SeccompProfile.Machine.Bytes.ToArray());
        File.GetUnixFileMode(machine).ShouldBe(OwnerOnly);
        // And a private workspace's two fixed /etc files, which the agent reads inside the container: 0644.
        var hosts = runner.Seal.Profile.HostsHostPath;
        var hostname = runner.Seal.Profile.HostnameHostPath;
        var containerenv = runner.Seal.Profile.ContainerenvHostPath;
        // And the empty sudoers file a room machine binds over the image's rule (Task 6).
        var sudoers = runner.Seal.Profile.SudoersHostPath;
        File.ReadAllText(hosts).ShouldBe("127.0.0.1 localhost\n::1 localhost\n");
        File.ReadAllText(hostname).ShouldBe("localhost\n");
        File.ReadAllText(containerenv).ShouldBe("");
        File.ReadAllText(sudoers).ShouldBe("");
        foreach (var file in new[] { hosts, hostname, containerenv, sudoers })
            File.GetUnixFileMode(file).ShouldBe(OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead, file);
        // Written to temp files and renamed: nothing else is left in the folder.
        Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .ShouldBe(new[] { FileName, SeccompProfile.Machine.FileName, Path.GetFileName(hosts), Path.GetFileName(hostname), Path.GetFileName(containerenv),
                Path.GetFileName(sudoers) }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task the_service_refuses_to_start_when_it_cannot_write_the_profile()
    {
        var folder = NewFolder();
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Start(folder));
        ex.Message.ShouldBe($"The sandbox can't write its seccomp profile into {folder}. Sandbox:SharedDirectory must be a folder the service can write; under Docker Compose it is the Podman socket's folder, mounted read-write at /run/podman.");

        // Control: the same folder, writable, starts.
        File.SetUnixFileMode(folder, OwnerAll);
        await Start(folder);
        File.Exists(Path.Join(folder, FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task the_service_refuses_a_host_folder_that_is_not_a_full_path()
    {
        var folder = NewFolder();
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Start(folder, c => c.SharedDirectoryOnHost = "podman"));
        ex.Message.ShouldBe("Sandbox:SharedDirectoryOnHost must be a full path (it starts with /), not podman.");

        // Control: a full path starts.
        await Start(folder, c => c.SharedDirectoryOnHost = folder);
    }

    [Fact]
    public async Task the_service_refuses_to_start_without_a_folder_when_the_endpoint_is_not_a_socket()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartOverTcp(null));
        ex.Message.ShouldBe("Sandbox:SharedDirectory is required when Sandbox:Endpoint is not a unix socket.");

        // Control: the same, with the folder given, starts and writes there.
        var folder = NewFolder();
        await StartOverTcp(folder);
        File.Exists(Path.Join(folder, FileName)).ShouldBeTrue();

        async Task StartOverTcp(string sharedDirectory)
        {
            var settings = podman.Settings(_prefix);
            settings.EgressDirectory = Meshstead.TestSupport.SandboxEgressArgs.NewFolder();
            var container = new ContainerSettings { Endpoint = "tcp://127.0.0.1:1" };
            if (sharedDirectory is not null) container.SharedDirectory = sharedDirectory;
            var runner = new ContainerSandboxRunner(podman.Docker, Options.Create(settings), Options.Create(container), new StubEngine(),
                new EgressSockets(Options.Create(settings), new ContainerEgressPlacement(settings, container), TimeProvider.System, NullLogger<EgressSockets>.Instance), new NoRunnerDelays(),
                TimeProvider.System, NullLogger<ContainerSandboxRunner>.Instance);
            await runner.StartAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task podman_opens_the_profile_at_its_host_path()
    {
        // The folder the service writes is not the path Podman is given: the shape of the service in a container.
        var tmp = NewFolder();
        var real = Path.Join(tmp, "real");
        var link = Path.Join(tmp, "link");
        Directory.CreateDirectory(real);
        Directory.CreateSymbolicLink(link, real);

        var runner = await Start(real, c => c.SharedDirectoryOnHost = link);
        var key = PodmanFixture.NewKey();
        var unshare = await PodmanFixture.Bash(runner, key, "unshare -U true");
        unshare.ExitCode.ShouldNotBe(0);
        unshare.Stderr.ShouldContain("Operation not permitted");
        var inspect = await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key));
        inspect.HostConfig.SecurityOpt.ShouldBe(["no-new-privileges", $"seccomp={link}/{FileName}"]);

        // Control: a host path where the file is not. Every create fails, with one fixed message that names that path.
        var absent = Path.Join(tmp, "absent");
        var log = new CapturedLog();
        var broken = await Start(real, c => c.SharedDirectoryOnHost = absent, log);
        log.Informations.ShouldContain($"Seccomp profile written to {real}/{FileName}; Podman is given {absent}/{FileName}");
        var expected = $"Podman can't open the seccomp profile at {absent}/{FileName}: the path is wrong, or Podman's user can't read the file. Sandbox:SharedDirectoryOnHost must be the folder Sandbox:SharedDirectory as Podman sees it, and the file is readable only by the user the service runs as; under Docker Compose both folders come from MESHSTEAD_PODMAN_DIR and the service runs as the socket's owner.";
        var other = PodmanFixture.NewKey();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => PodmanFixture.Bash(broken, other, "true"));
        ex.Message.ShouldBe(expected);
        log.Errors.ShouldBe([expected + " (DockerApiException)"]);
        (await ContainersOf(other)).ShouldBeEmpty();

        // The helper's create goes the same way: the checkpoint is not made, and the same message is logged for it.
        var checkpoint = await broken.Checkpoints.EnsureAsync(other, CheckpointId.ForTurn(Guid.NewGuid()), TimeSpan.FromSeconds(60), CancellationToken.None);
        checkpoint.ShouldBe(CheckpointState.Failed);
        log.Errors.ShouldBe([expected + " (DockerApiException)", expected + " (DockerApiException)"]);
        (await ContainersOf(other)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_missing_profile_file_is_written_again_before_the_next_container_or_helper()
    {
        var folder = NewFolder();
        var runner = await Start(folder);
        var path = Path.Join(folder, FileName);
        var key = PodmanFixture.NewKey();
        (await PodmanFixture.Bash(runner, key, "echo one")).Stdout.ShouldBe("one\n");

        // The file is read only at create: the container already made keeps running under the profile without it.
        File.Delete(path);
        var two = await PodmanFixture.Bash(runner, key, "echo two; unshare -U true");
        two.Stdout.ShouldBe("two\n");
        two.Stderr.ShouldContain("Operation not permitted");
        File.Exists(path).ShouldBeFalse();

        // A new container: the file is written again first.
        await runner.StopAsync(key, CancellationToken.None);
        (await ContainersOf(key)).ShouldBeEmpty();
        (await PodmanFixture.Bash(runner, key, "echo three")).Stdout.ShouldBe("three\n");
        File.ReadAllBytes(path).ShouldBe(SeccompProfile.Embedded.Bytes.ToArray());

        // A private container also binds the two fixed /etc files: one that is missing is written again too.
        File.Delete(runner.Seal.Profile.HostnameHostPath);
        (await PodmanFixture.Bash(runner, PodmanFixture.NewPrivateKey(), "cat /etc/hostname")).Stdout.ShouldBe("localhost\n");
        File.Exists(runner.Seal.Profile.HostnameHostPath).ShouldBeTrue();

        // A helper: the same.
        File.Delete(path);
        var four = await runner.RunAsync(new RunSpec(key, ["bash", "-lc", "echo four"], null, TimeSpan.FromSeconds(60),
            SandboxLimits.MaxOutputBytes, CheckpointId.ForTurn(Guid.NewGuid())), CancellationToken.None);
        four.Checkpoint.ShouldBe(CheckpointState.Created);
        four.Stdout.ShouldBe("four\n");
        File.ReadAllBytes(path).ShouldBe(SeccompProfile.Embedded.Bytes.ToArray());
    }

    [Fact]
    public async Task an_empty_folder_left_at_a_fixed_files_path_is_replaced_and_a_full_one_refused()
    {
        // A create whose bind source was missing leaves Podman's empty folder at that path, which no rename can replace.
        var folder = NewFolder();
        var runner = await Start(folder);
        var hostname = runner.Seal.Profile.HostnameHostPath;
        File.Delete(hostname);
        Directory.CreateDirectory(hostname);
        (await PodmanFixture.Bash(runner, PodmanFixture.NewPrivateKey(), "cat /etc/hostname")).Stdout.ShouldBe("localhost\n");
        File.ReadAllText(hostname).ShouldBe("localhost\n");

        // A folder with something in it is not one Podman left: it stays, and the create says why it can't go on.
        File.Delete(hostname);
        Directory.CreateDirectory(hostname);
        File.WriteAllText(Path.Join(hostname, "kept"), "x");
        var refused = await Should.ThrowAsync<Exception>(() => PodmanFixture.Bash(runner, PodmanFixture.NewPrivateKey(), "true"));
        refused.ToString().ShouldContain("can't write it again");
        File.Exists(Path.Join(hostname, "kept")).ShouldBeTrue();
    }

    [Fact]
    public async Task a_profile_that_cannot_be_written_again_before_a_create_names_both_paths()
    {
        var folder = NewFolder();
        var log = new CapturedLog();
        var runner = await Start(folder, log: log);
        File.Delete(Path.Join(folder, FileName));
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var expected = $"The seccomp profile at {folder}/{FileName} was missing, and the sandbox can't write it again into {folder}. Sandbox:SharedDirectory must be a folder the service can write; under Docker Compose it is the Podman socket's folder, mounted read-write at /run/podman.";
        var key = PodmanFixture.NewKey();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => PodmanFixture.Bash(runner, key, "true"));
        ex.Message.ShouldBe(expected);
        log.Errors.ShouldBe([expected + " (UnauthorizedAccessException)"]);
        (await ContainersOf(key)).ShouldBeEmpty();

        // Control: the folder writable again, the next command writes the file and runs.
        File.SetUnixFileMode(folder, OwnerAll);
        (await PodmanFixture.Bash(runner, key, "echo ran")).Stdout.ShouldBe("ran\n");
        File.Exists(Path.Join(folder, FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_relative_shared_folder_is_made_absolute()
    {
        // Podman resolves a relative path against its own working directory, not the service's.
        var folder = NewFolder();
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), folder);
        Path.IsPathFullyQualified(relative).ShouldBeFalse(relative);
        var runner = await Start(relative);
        var key = PodmanFixture.NewKey();
        var unshare = await PodmanFixture.Bash(runner, key, "unshare -U true");
        unshare.Stderr.ShouldContain("Operation not permitted");
        var inspect = await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key));
        inspect.HostConfig.SecurityOpt.ShouldBe(["no-new-privileges", $"seccomp={folder}/{FileName}"]);
    }

    [Fact]
    public async Task a_folder_named_unconfined_keeps_its_container()
    {
        // The profile's own entry holds the folder's path; the seal's check for "unconfined" options must not read it.
        var folder = Path.Join(NewFolder(), "unconfined");
        Directory.CreateDirectory(folder);
        var runner = await Start(folder);
        var key = PodmanFixture.NewKey();
        (await PodmanFixture.Bash(runner, key, "true")).ExitCode.ShouldBe(0);
        var first = (await ContainersOf(key)).ShouldHaveSingleItem().ID;
        (await PodmanFixture.Bash(runner, key, "true")).ExitCode.ShouldBe(0);
        (await ContainersOf(key)).ShouldHaveSingleItem().ID.ShouldBe(first, "the container was replaced on its second command");

        // Control: an unconfined option beside the profile is still refused.
        var inspect = await podman.Docker.Containers.InspectContainerAsync(first);
        runner.Seal.Difference(inspect, key, false, true).ShouldBeNull();
        inspect.HostConfig.SecurityOpt = [.. inspect.HostConfig.SecurityOpt, "apparmor=unconfined"];
        runner.Seal.Difference(inspect, key, false, true).ShouldBe("security options");
    }

    [Fact]
    public async Task concurrent_writers_never_show_a_partial_file()
    {
        // Eight writers of one folder (as many runners in one process, or creates at once) and a reader of the real name.
        // With the temp file and rename, every open of the name sees a whole file, so a correct write cannot fail this:
        // the name always exists after the first write, and each read gets one complete inode. An in-place write
        // truncates the file first, which the reader sees as a short read or a refused open.
        var folder = NewFolder();
        var expected = SeccompProfile.Embedded.Bytes.ToArray();
        var writers = Enumerable.Range(0, 8)
            .Select(_ => new ProfileFile(SeccompProfile.Embedded, folder, folder, NullLogger.Instance)).ToList();
        writers[0].Write();
        var path = Path.Join(folder, FileName);
        var stop = false;
        long reads = 0, bad = 0;
        var reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                try
                {
                    var bytes = File.ReadAllBytes(path);
                    if (!bytes.AsSpan().SequenceEqual(expected)) Interlocked.Increment(ref bad);
                }
                catch (IOException)
                {
                    Interlocked.Increment(ref bad);
                }
                Interlocked.Increment(ref reads);
            }
        });
        await Task.WhenAll(writers.Select(w => Task.Run(() =>
        {
            for (var i = 0; i < 300; i++) w.Write();
        })));
        Volatile.Write(ref stop, true);
        await reader;

        reads.ShouldBeGreaterThan(0);
        bad.ShouldBe(0, $"{bad} of {reads} reads saw a partial or missing file");
        Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).Count(f => f.StartsWith('.')).ShouldBe(0, "a temp file was left");
        File.GetUnixFileMode(path).ShouldBe(OwnerOnly);
    }

    // ---- what the profile refuses ---------------------------------------------------------------------------

    [Fact]
    public async Task a_run_cannot_create_a_user_namespace()
    {
        var runner = await Start(NewFolder());
        var key = PodmanFixture.NewKey();
        var unshare = await PodmanFixture.Bash(runner, key, "unshare -U true");
        unshare.ExitCode.ShouldNotBe(0);
        unshare.Stderr.ShouldContain("Operation not permitted");

        var probe = await ProbeAsync(runner, key);
        probe["unshare"].ShouldBe("refused EPERM");
        probe["clone(NEWUSER)"].ShouldBe("refused EPERM");

        // Control: the same probe in a container with the same flags but Podman's default profile.
        var control = await ProbeWithoutProfileAsync(runner);
        control["unshare"].ShouldStartWith("allowed");
        control["clone(NEWUSER)"].ShouldBe("allowed");
    }

    [Fact]
    public async Task a_run_cannot_use_the_kernel_keyring()
    {
        var runner = await Start(NewFolder());
        var probe = await ProbeAsync(runner, PodmanFixture.NewKey());
        probe["keyctl"].ShouldBe("refused EPERM");
        probe["add_key"].ShouldBe("refused EPERM");
        probe["request_key"].ShouldBe("refused EPERM");

        var control = await ProbeWithoutProfileAsync(runner);
        control["keyctl"].ShouldStartWith("allowed");
    }

    [Fact]
    public async Task io_uring_is_not_implemented_and_threads_still_start()
    {
        var runner = await Start(NewFolder());
        var probe = await ProbeAsync(runner, PodmanFixture.NewKey());
        probe["io_uring_setup"].ShouldBe("refused ENOSYS");
        // glibc falls back to clone only on "not implemented"; the four lines below are what that fallback keeps working.
        probe["clone3"].ShouldBe("refused ENOSYS");
        probe["unshare(CLONE_FS)"].ShouldBe("works");
        probe["thread"].ShouldBe("works");
        probe["fork"].ShouldBe("works, child exit 7");
        probe["subprocess"].ShouldBe("exit 0");

        // Control: Podman's default lets clone3 through.
        (await ProbeWithoutProfileAsync(runner))["clone3"].ShouldStartWith("allowed");
    }

    [Fact]
    public async Task setns_and_open_tree_are_refused()
    {
        var runner = await Start(NewFolder());
        var probe = await ProbeAsync(runner, PodmanFixture.NewKey());
        probe["setns"].ShouldBe("refused EPERM");
        probe["open_tree"].ShouldBe("refused EPERM");

        // Control: under Podman's default, setns reaches the kernel (a bad descriptor) and open_tree works.
        var control = await ProbeWithoutProfileAsync(runner);
        control["setns"].ShouldBe("refused EBADF");
        control["open_tree"].ShouldStartWith("allowed");
    }

    [Fact]
    public async Task mount_is_refused_even_with_sys_admin()
    {
        // Neither shape is the product's: the container exists only to give mount the capability it would otherwise lack.
        var runner = await Start(NewFolder());
        (await MountAsSysAdminAsync(runner.Seal.SecurityOptions(SealProfile.Shared))).ShouldBe("mount refused EPERM");
        // Control: the same container under Podman's default profile mounts it.
        (await MountAsSysAdminAsync(WithoutProfile(runner.Seal.SecurityOptions(SealProfile.Shared)))).ShouldBe("mount allowed");
    }

    [Fact]
    public async Task a_helper_runs_under_the_profile()
    {
        var folder = NewFolder();
        var runner = await Start(folder);
        var key = PodmanFixture.NewKey();
        await podman.Docker.Volumes.CreateAsync(new VolumesCreateParameters { Name = SandboxNames.CheckpointVolume(_prefix, key) });
        var parameters = new HelperFlags(podman.Settings(_prefix), runner.Seal).For(key, HelperAccess.Look, ["python3", "-I", "-c", HelperProbe]);

        var (securityOpt, output) = await RunToEndAsync(parameters);
        securityOpt.ShouldBe(["no-new-privileges", $"seccomp={folder}/{FileName}"]);
        var lines = SyscallProbe.Read(output);
        lines["unshare"].ShouldBe("refused EPERM");
        lines["open_by_handle_at"].ShouldBe("refused EPERM");

        // Control: the same helper under Podman's default profile: open_by_handle_at reaches the kernel (a bad handle).
        var control = new HelperFlags(podman.Settings(_prefix), runner.Seal).For(key, HelperAccess.Look, ["python3", "-I", "-c", HelperProbe]);
        control.HostConfig.SecurityOpt = WithoutProfile(control.HostConfig.SecurityOpt);
        var (_, controlOutput) = await RunToEndAsync(control);
        SyscallProbe.Read(controlOutput)["open_by_handle_at"].ShouldBe("refused EINVAL");
    }

    /// <summary>A new user namespace and open_by_handle_at, each in a fresh child process.</summary>
    private const string HelperProbe = """
        import ctypes, errno, os, platform
        libc = ctypes.CDLL(None, use_errno=True)
        N = {"x86_64": dict(unshare=272, open_by_handle_at=304), "aarch64": dict(unshare=97, open_by_handle_at=265)}[platform.machine()]
        def call(name, *args):
            pid = os.fork()
            if pid:
                os.waitpid(pid, 0); return
            ctypes.set_errno(0)
            r = libc.syscall(N[name], *args)
            e = ctypes.get_errno()
            print(name, "allowed" if r >= 0 else "refused " + errno.errorcode.get(e, str(e)), flush=True)
            os._exit(0)
        call("unshare", 0x10000000)
        call("open_by_handle_at", -100, ctypes.create_string_buffer(136), 0)
        """;

    private const string MountProbe = """
        import ctypes, errno
        libc = ctypes.CDLL(None, use_errno=True)
        r = libc.mount(b"none", b"/mnt", b"tmpfs", 0, None)
        print("mount allowed" if r == 0 else "mount refused " + errno.errorcode.get(ctypes.get_errno(), "?"))
        """;

    // ---- helpers --------------------------------------------------------------------------------------------

    private string NewFolder()
    {
        var folder = Path.Join(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        _folders.Add(folder);
        return folder;
    }

    private Task<ContainerSandboxRunner> Start(string folder, Action<ContainerSettings> configure = null, ILogger<ContainerSandboxRunner> log = null) =>
        podman.StartRunnerAsync(_prefix, configureContainer: c =>
        {
            c.SharedDirectory = folder;
            configure?.Invoke(c);
        }, log: log);

    /// <summary>The probe through the runner, as a command in the workspace: the script on stdin.</summary>
    private static async Task<IReadOnlyDictionary<string, string>> ProbeAsync(ContainerSandboxRunner runner, string key)
    {
        var run = await runner.RunAsync(new RunSpec(key, ["python3", "-I", "-"], SyscallProbe.Python, TimeSpan.FromSeconds(60),
            SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
        run.ExitCode.ShouldBe(0, run.Stderr);
        return SyscallProbe.Read(run.Stdout);
    }

    /// <summary>The probe in a container made by hand from the seal's flags with the seccomp entry removed.</summary>
    private async Task<IReadOnlyDictionary<string, string>> ProbeWithoutProfileAsync(ContainerSandboxRunner runner)
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        var parameters = runner.Seal.For(PodmanFixture.NewKey(), image.Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal)), false, true);
        parameters.Name = $"{_prefix}-control-{Guid.NewGuid():N}";
        parameters.HostConfig.Mounts = [];
        parameters.HostConfig.SecurityOpt = WithoutProfile(parameters.HostConfig.SecurityOpt);
        var id = await StartByHandAsync(parameters);
        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["python3", "-I", "-c", SyscallProbe.Python]);
        exit.ShouldBe(0, stderr);
        return SyscallProbe.Read(stdout);
    }

    /// <summary>
    /// <c>mount</c> of a tmpfs as <c>0:0</c> holding <c>SYS_ADMIN</c> (and nothing else), with no new privileges and
    /// <paramref name="securityOpt"/>; returns the probe's line.
    /// </summary>
    private async Task<string> MountAsSysAdminAsync(IList<string> securityOpt)
    {
        var id = await StartByHandAsync(new CreateContainerParameters
        {
            Name = $"{_prefix}-mount-{Guid.NewGuid():N}",
            Image = PodmanFixture.Image,
            User = "0:0",
            Cmd = ["tail", "-f", "/dev/null"],
            HostConfig = new HostConfig
            {
                NetworkMode = "none",
                ReadonlyRootfs = true,
                CapDrop = ["ALL"],
                CapAdd = ["SYS_ADMIN"],
                SecurityOpt = [.. securityOpt],
                Init = true,
            },
        });
        var (exit, stdout, stderr) = await ExecAsync(id, "0:0", ["python3", "-I", "-c", MountProbe]);
        exit.ShouldBe(0, stderr);
        return stdout.Trim();
    }

    private static List<string> WithoutProfile(IEnumerable<string> securityOpt) =>
        securityOpt.Where(o => !o.StartsWith("seccomp", StringComparison.Ordinal)).ToList();

    private async Task<string> StartByHandAsync(CreateContainerParameters parameters)
    {
        var created = await podman.Docker.Containers.CreateContainerAsync(parameters);
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        return created.ID;
    }

    /// <summary>Creates, starts and waits for a container whose command ends by itself; returns its security options and output.</summary>
    private async Task<(IList<string> SecurityOpt, string Output)> RunToEndAsync(CreateContainerParameters parameters)
    {
        var id = await StartByHandAsync(parameters);
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await podman.Docker.Containers.WaitContainerAsync(id, bound.Token);
        var inspect = await podman.Docker.Containers.InspectContainerAsync(id);
        using var logs = await podman.Docker.Containers.GetContainerLogsAsync(id, new ContainerLogsParameters { ShowStdout = true, ShowStderr = true },
            bound.Token);
        var (stdout, stderr) = await logs.ReadOutputToEndAsync(bound.Token);
        await podman.Docker.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true });
        return (inspect.HostConfig.SecurityOpt, stdout + stderr);
    }

    private async Task<(long Exit, string Stdout, string Stderr)> ExecAsync(string id, string user, IList<string> argv)
    {
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = user,
            Cmd = argv,
        });
        string stdout, stderr;
        using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters()))
            (stdout, stderr) = await stream.ReadOutputToEndAsync(CancellationToken.None);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var inspect = await podman.Docker.Exec.InspectContainerExecAsync(exec.ID);
            if (!inspect.Running) return (inspect.ExitCode ?? -1, stdout, stderr);
            await Task.Delay(50);
        }
        throw new TimeoutException("The exec did not end.");
    }

    /// <summary>Every container of this test's prefix that carries the workspace's key, workspace or helper, running or not.</summary>
    private async Task<List<ContainerListResponse>> ContainersOf(string key)
    {
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Labels is not null
            && c.Labels.TryGetValue(SealFlags.OwnerLabel, out var owner) && owner == _prefix
            && c.Labels.TryGetValue(SealFlags.WorkspaceLabel, out var workspace) && workspace == key).ToList();
    }

    private sealed class StubEngine : IEngineInfo
    {
        public Task<EngineInfo> GetAsync(CancellationToken ct) => Task.FromResult(new EngineInfo(true, true, true, true, true));
    }

    /// <summary>What the runner logs, by level. An entry that carries an exception carries its text too, so none slips past.</summary>
    private sealed class CapturedLog : ILogger<ContainerSandboxRunner>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Text)> _entries = new();

        public IReadOnlyList<string> Errors => Of(LogLevel.Error);
        public IReadOnlyList<string> Informations => Of(LogLevel.Information);

        private List<string> Of(LogLevel level) => _entries.Where(e => e.Level == level).Select(e => e.Text).ToList();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
            _entries.Enqueue((logLevel, formatter(state, exception) + (exception is null ? "" : " | " + exception)));
    }
}
