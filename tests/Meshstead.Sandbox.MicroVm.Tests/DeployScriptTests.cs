using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Meshstead.GuestProtocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// <c>deploy/vm/setup.sh</c>, <c>deploy/vm/build-images.sh</c> and <c>deploy/containers/build-runtime.sh</c>, run in a scratch copy of
/// <c>deploy/</c> with a fake <c>.env</c>, a fake device file for <c>/dev/kvm</c> (the script's <c>MESHSTEAD_KVM_DEVICE</c>) and stand-ins for
/// <c>sudo</c>, <c>setpriv</c>, <c>chown</c>, <c>podman</c> and <c>docker</c> that only write down what they were asked: never a live
/// deployment, never its <c>.env</c>, never Docker.
/// </summary>
public sealed class DeployScriptTests : IDisposable
{
    private static readonly string Repo = KvmFixture.RepoRoot();
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        foreach (var folder in _folders.Where(Directory.Exists)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>A scratch repository: <c>deploy/</c> with the script under test copied, the others stood in, and stand-ins on a PATH of their own.</summary>
    private sealed class Scratch
    {
        public required string Root { get; init; }
        public string Deploy => Path.Combine(Root, "deploy");
        public string Env => Path.Combine(Deploy, ".env");
        public string Egress => Path.Combine(Root, "egress");
        public string Bin => Path.Combine(Root, "bin");
        public string Calls => Path.Combine(Root, "calls.log");
        /// <summary>The folder each stand-in <c>podman</c> was run from, one line per call.</summary>
        public string Cwds => Calls + ".cwd";
        public string Device => Path.Combine(Root, "kvm");
        public IReadOnlyList<string> CallLines => File.Exists(Calls) ? File.ReadAllLines(Calls) : [];
    }

    private static void Put(string path, string text, bool executable = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (executable) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private Scratch NewScratch(string env = "")
    {
        var root = Path.Combine(Path.GetTempPath(), "msdeploy-" + Guid.NewGuid().ToString("N")[..10]);
        _folders.Add(root);
        var s = new Scratch { Root = root };
        Directory.CreateDirectory(s.Egress);
        Put(s.Device, "");
        // The scripts under test, as they are in the repository.
        foreach (var script in new[] { "containers/build-runtime.sh", "vm/setup.sh", "vm/build-images.sh" }.Where(f => File.Exists(Path.Combine(Repo, "deploy", f))))
        {
            Put(Path.Combine(s.Deploy, script), File.ReadAllText(Path.Combine(Repo, "deploy", script)), executable: true);
        }
        Put(s.Env, $"MESHSTEAD_SANDBOX_UID={Id("-u")}\nMESHSTEAD_SANDBOX_GID={Id("-g")}\nMESHSTEAD_EGRESS_DIR={s.Egress}\n{env}");
        // Stand-ins: each writes down its command line. sudo runs the command as the caller (after `-u <user>`), with the variables it was given.
        Put(Path.Combine(s.Bin, "sudo"), "#!/bin/bash\necho \"sudo $*\" >> \"$CALLS\"\nshift 2\nexec /usr/bin/env \"$@\"\n", executable: true);
        Put(Path.Combine(s.Bin, "podman"), "#!/bin/bash\necho \"podman $*\" >> \"$CALLS\"\npwd >> \"$CALLS.cwd\"\n", executable: true);
        // docker answers an image's id, labels and environment (build-images.sh writes root.json from them).
        Put(Path.Combine(s.Bin, "docker"), "#!/bin/bash\necho \"docker $*\" >> \"$CALLS\"\ncase \"$*\" in\n" +
            $"  *'{{{{.Id}}}}'*) echo sha256:{new string('a', 64)} ;;\n  *Labels*) echo '{{}}' ;;\n  *Env*) echo '[]' ;;\nesac\n", executable: true);
        // setpriv runs the command as the caller; chown only writes down (the tests are not root).
        Put(Path.Combine(s.Bin, "setpriv"), "#!/bin/bash\necho \"setpriv $*\" >> \"$CALLS\"\nwhile [[ $1 == --* ]]; do shift; done\nexec \"$@\"\n", executable: true);
        Put(Path.Combine(s.Bin, "chown"), "#!/bin/bash\necho \"chown $*\" >> \"$CALLS\"\n", executable: true);
        // The files the build scripts copy into their build contexts, and the scripts they run there, written down only.
        foreach (var file in new[] { "sandbox-runtime.Dockerfile", "egress-forwarder.py", "workspace/x", "vm/guest-init", "vm/guest-sleep", "vm/guest-busy", "vm/guest-root.Dockerfile", "vm/guest-storage.conf", "vm/docker", "vm/meshstead-compose", "vm/versions.env", "vm/root-image.Dockerfile" })
            Put(Path.Combine(s.Deploy, file), "x");
        Put(Path.Combine(s.Deploy, "vm", "fetch.sh"), "#!/bin/bash\necho \"fetch.sh $*\" >> \"$CALLS\"\n", executable: true);
        Put(Path.Combine(s.Deploy, "vm", "build-root.sh"), "#!/bin/bash\necho \"build-root.sh $*\" >> \"$CALLS\"\n", executable: true);
        Put(Path.Combine(root, "Directory.Build.props"), "x");
        Put(Path.Combine(root, "nuget.config"), "x");
        Put(Path.Combine(root, "src", "Meshstead.GuestProtocol", "a.cs"), "x");
        Put(Path.Combine(root, "src", "Meshstead.GuestAgent", "a.cs"), "x");
        return s;
    }

    private static string Id(string flag)
    {
        using var p = Process.Start(new ProcessStartInfo("/usr/bin/id", flag) { RedirectStandardOutput = true })!;
        var text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return text;
    }

    private static Task<Run.Outcome> RunAsync(Scratch s, string script, params string[] args) =>
        Run.Async("/bin/bash", [Path.Combine(s.Deploy, script), .. args], TimeSpan.FromSeconds(60), new Dictionary<string, string>
        {
            ["PATH"] = s.Bin + ":/usr/bin:/bin",
            ["CALLS"] = s.Calls,
            ["MESHSTEAD_KVM_DEVICE"] = s.Device,
            // The refusal of other architectures is its own row; the rest stand on an x86_64 host whatever this one is.
            ["MESHSTEAD_SETUP_ARCH"] = "x86_64",
        });

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string? Value(Scratch s, string key) =>
        File.ReadAllLines(s.Env).Where(l => l.StartsWith(key + "=", StringComparison.Ordinal)).Select(l => l[(key.Length + 1)..]).LastOrDefault();

    /// <summary>The control the rows below stand on: the device file has a group that is not root's.</summary>
    private static uint DeviceGid(Scratch s)
    {
        var gid = HostStat.Of(s.Device)!.Value.Gid;
        Assert.SkipWhen(gid == 0, "This account's group is 0, so a device file of its own cannot stand in for a kvm group.");
        return gid;
    }

    // ---- setup.sh -----------------------------------------------------------------------------------------------

    /// <summary>
    /// A <c>/dev/kvm</c> of group 0 (a <c>root:root 0666</c> host) is refused with its sentence, before anything is written: <c>.env</c> is
    /// the bytes it was, no folder is made and nothing is built. The control: the same scratch with a device of a real group succeeds.
    /// </summary>
    [Fact]
    public async Task a_dev_kvm_of_group_zero_is_refused_with_its_sentence_before_anything_is_written()
    {
        var s = NewScratch();
        DeviceGid(s);
        (await RunAsync(s, "vm/setup.sh")).ShouldSucceed("control: a device of a real group");
        File.Delete(s.Env);
        Put(s.Env, "MESHSTEAD_SANDBOX_UID=1\nMESHSTEAD_SANDBOX_GID=1\nMESHSTEAD_EGRESS_DIR=" + Path.Combine(s.Root, "other") + "\n");
        var before = Sha(s.Env);
        File.Delete(s.Calls);

        var run = await Run.Async("/bin/bash", [Path.Combine(s.Deploy, "vm", "setup.sh")], TimeSpan.FromSeconds(60), new Dictionary<string, string>
        {
            ["PATH"] = s.Bin + ":/usr/bin:/bin", ["CALLS"] = s.Calls, ["MESHSTEAD_KVM_DEVICE"] = "/dev/null", ["MESHSTEAD_SETUP_ARCH"] = "x86_64",
        });

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain("/dev/kvm belongs to group 0, not a kvm group; giving the sandbox root's group is not allowed. Give /dev/kvm a kvm group (your distribution's KVM setup does) and run this again.");
        Sha(s.Env).ShouldBe(before);
        Directory.Exists(Path.Combine(s.Root, "other")).ShouldBeFalse("a folder was made before the refusal");
        s.CallLines.ShouldBeEmpty("something was built or run before the refusal");
    }

    [Fact]
    public async Task a_computer_with_no_kvm_is_refused_before_anything_is_written()
    {
        var s = NewScratch();
        File.Delete(s.Device);
        var before = Sha(s.Env);

        var run = await RunAsync(s, "vm/setup.sh");

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain("has no KVM");
        Sha(s.Env).ShouldBe(before);
        Directory.Exists(Path.Combine(s.Egress, "vm")).ShouldBeFalse();
    }

    [Fact]
    public async Task another_architecture_is_refused_before_anything_is_written()
    {
        var s = NewScratch();
        DeviceGid(s);
        var before = Sha(s.Env);

        var run = await Run.Async("/bin/bash", [Path.Combine(s.Deploy, "vm", "setup.sh")], TimeSpan.FromSeconds(60), new Dictionary<string, string>
        {
            ["PATH"] = s.Bin + ":/usr/bin:/bin", ["CALLS"] = s.Calls, ["MESHSTEAD_KVM_DEVICE"] = s.Device, ["MESHSTEAD_SETUP_ARCH"] = "aarch64",
        });

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain("microVMs run only on x86_64 for now; this computer is aarch64.");
        Sha(s.Env).ShouldBe(before);
        Directory.Exists(Path.Combine(s.Egress, "vm")).ShouldBeFalse();
    }

    /// <summary>
    /// The first run writes the kvm group, the memory and CPUs, their limit and the override into <c>.env</c> and makes the folders; a second run
    /// leaves <c>.env</c> byte for byte as the first left it, and does not even rewrite it (its modification time stays).
    /// </summary>
    [Fact]
    public async Task a_second_run_leaves_env_as_the_first_left_it()
    {
        var s = NewScratch("MESHSTEAD_DB_PASSWORD=keep-me\n");
        var gid = DeviceGid(s);

        var first = await RunAsync(s, "vm/setup.sh");

        first.ShouldSucceed("first run");
        Value(s, "MESHSTEAD_KVM_GID").ShouldBe(gid.ToString(CultureInfo.InvariantCulture));
        var memory = int.Parse(Value(s, "MESHSTEAD_SANDBOX_MEMORY_MB")!, CultureInfo.InvariantCulture);
        (memory > 0 && memory % 1024 == 0).ShouldBeTrue($"the machines' memory is whole GB: {memory}");
        int.Parse(Value(s, "MESHSTEAD_SANDBOX_CPUS")!, CultureInfo.InvariantCulture).ShouldBeGreaterThanOrEqualTo(1);
        Value(s, "MESHSTEAD_SANDBOX_LIMIT_MB").ShouldBe((memory + 512).ToString(CultureInfo.InvariantCulture));
        Value(s, "COMPOSE_FILE").ShouldBe("compose.yaml:compose.microvm.yaml");
        Value(s, "MESHSTEAD_DB_PASSWORD").ShouldBe("keep-me", "a line that is not setup.sh's was changed");
        foreach (var folder in new[] { "vm", "vm/shared", "vm/shared/empty" })
            File.GetUnixFileMode(Path.Combine(s.Egress, folder)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, folder);

        var bytes = Sha(s.Env);
        var written = File.GetLastWriteTimeUtc(s.Env);
        await Task.Delay(1100, TestContext.Current.CancellationToken);
        (await RunAsync(s, "vm/setup.sh")).ShouldSucceed("second run");

        Sha(s.Env).ShouldBe(bytes, ".env changed on a second run");
        File.GetLastWriteTimeUtc(s.Env).ShouldBe(written, ".env was rewritten by a second run");
        s.CallLines.Count(l => l.StartsWith("podman build -t meshstead-sandbox-runtime:local", StringComparison.Ordinal)).ShouldBe(2, "each run builds");
    }

    /// <summary>
    /// A host whose kvm group changed gets the new group and nothing else changed: a memory and CPU count the owner set stay, the limit follows the
    /// memory, and a <c>COMPOSE_FILE</c> with other files gets the override added once.
    /// </summary>
    [Fact]
    public async Task a_changed_kvm_group_changes_only_that_line_and_what_follows_from_it()
    {
        var s = NewScratch("MESHSTEAD_KVM_GID=1\nMESHSTEAD_SANDBOX_MEMORY_MB=4096\nMESHSTEAD_SANDBOX_CPUS=3\nMESHSTEAD_SANDBOX_LIMIT_MB=1\nCOMPOSE_FILE=compose.yaml:compose.extra.yaml\n");
        var gid = DeviceGid(s);

        (await RunAsync(s, "vm/setup.sh")).ShouldSucceed("run");

        Value(s, "MESHSTEAD_KVM_GID").ShouldBe(gid.ToString(CultureInfo.InvariantCulture));
        Value(s, "MESHSTEAD_SANDBOX_MEMORY_MB").ShouldBe("4096", "the owner's memory was overwritten");
        Value(s, "MESHSTEAD_SANDBOX_CPUS").ShouldBe("3", "the owner's CPU count was overwritten");
        Value(s, "MESHSTEAD_SANDBOX_LIMIT_MB").ShouldBe("4608");
        Value(s, "COMPOSE_FILE").ShouldBe("compose.yaml:compose.extra.yaml:compose.microvm.yaml");
        File.ReadAllLines(s.Env).Count(l => l.StartsWith("MESHSTEAD_KVM_GID=", StringComparison.Ordinal)).ShouldBe(1, "the gid line was added again");
        var after = Sha(s.Env);

        (await RunAsync(s, "vm/setup.sh")).ShouldSucceed("second run");
        Sha(s.Env).ShouldBe(after);
    }

    /// <summary>It stops no container, recreates no service and writes no marker: it builds, and says how to recreate the service.</summary>
    [Fact]
    public async Task setup_touches_no_container_and_writes_no_marker()
    {
        var s = NewScratch();
        DeviceGid(s);

        var run = await RunAsync(s, "vm/setup.sh");

        run.ShouldSucceed("run");
        s.CallLines.ShouldNotContain(l => l.StartsWith("docker", StringComparison.Ordinal), "setup.sh ran docker");
        s.CallLines.ShouldNotContain(l => l.StartsWith("podman stop", StringComparison.Ordinal) || l.StartsWith("podman rm", StringComparison.Ordinal), "setup.sh stopped a container");
        File.Exists(Path.Combine(s.Egress, "vm", "migrated")).ShouldBeFalse();
        run.Stdout.ShouldContain("up -d --force-recreate sandbox");
    }

    /// <summary>
    /// <c>setup.sh</c> runs as root, and the sandbox account owns the egress folder, so that account can plant a link where a folder goes. A link
    /// (or a file, or a folder of another owner) at any of the three paths is refused with its sentence before anything is changed: <c>.env</c> is
    /// the bytes it was, nothing is run, no further folder is made, and the link's target keeps its mode and its owner (a root run of
    /// <c>install -d -m 0700 -o</c> would have changed both). The control: the same layout with real folders succeeds.
    /// </summary>
    [Theory]
    [InlineData("vm", "a link")]
    [InlineData("vm/shared", "a link")]
    [InlineData("vm/shared/empty", "a link")]
    [InlineData("vm/shared/empty", "a dangling link")]
    [InlineData("vm/shared/empty", "a file")]
    [InlineData("vm", "a folder of another owner")]
    public async Task a_link_a_file_or_a_stranger_at_a_vm_folder_path_is_refused_and_nothing_is_changed(string path, string plant)
    {
        var s = NewScratch();
        DeviceGid(s);
        var target = Path.Combine(s.Root, "victim");
        Directory.CreateDirectory(target);
        var worldReadable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(target, worldReadable);
        var owner = HostStat.Of(target)!.Value;
        // The folders above the planted one are the account's own, as a first run leaves them.
        var planted = Path.Combine(s.Egress, path);
        for (var parent = Path.GetDirectoryName(planted)!; parent != s.Egress; parent = Path.GetDirectoryName(parent)!)
            Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        switch (plant)
        {
            case "a link": File.CreateSymbolicLink(planted, target); break;
            case "a dangling link": File.CreateSymbolicLink(planted, Path.Combine(s.Root, "nowhere")); break;
            case "a file": File.WriteAllText(planted, ""); break;
            default:
                // Another owner: the account the .env names is not the one that owns the folder.
                Directory.CreateDirectory(planted);
                Put(s.Env, File.ReadAllText(s.Env).Replace("MESHSTEAD_SANDBOX_UID=" + Id("-u"), "MESHSTEAD_SANDBOX_UID=" + (int.Parse(Id("-u"), CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
                break;
        }
        var before = Sha(s.Env);
        var made = Directory.EnumerateFileSystemEntries(s.Egress, "*", SearchOption.AllDirectories).Order().ToList();

        var run = await RunAsync(s, "vm/setup.sh");

        run.Exit.ShouldNotBe(0, "setup.sh went on over " + plant + " at " + path);
        run.Stderr.ShouldContain(Path.Combine(s.Egress, path) + " is a link, is not a folder, or does not belong to the sandbox account");
        run.Stderr.ShouldContain("nothing was changed");
        Sha(s.Env).ShouldBe(before, ".env was written");
        s.CallLines.ShouldBeEmpty("something was run or built before the refusal");
        Directory.EnumerateFileSystemEntries(s.Egress, "*", SearchOption.AllDirectories).Order().ToList().ShouldBe(made, "a folder was made");
        var after = HostStat.Of(target)!.Value;
        (after.Uid, after.Gid, after.Permissions).ShouldBe((owner.Uid, owner.Gid, owner.Permissions), "the link's target was changed");
        Directory.EnumerateFileSystemEntries(target).ShouldBeEmpty("something was made inside the link's target");
    }

    /// <summary>The folders are made by the sandbox account itself (the script's <c>sudo -u "#uid"</c>), never as the user that runs the script.</summary>
    [Fact]
    public async Task the_vm_folders_are_made_as_the_sandbox_account()
    {
        var s = NewScratch();
        DeviceGid(s);

        (await RunAsync(s, "vm/setup.sh")).ShouldSucceed("run");

        s.CallLines.ShouldContain(l => l.StartsWith("sudo -u #" + Id("-u") + " install -d -m 0700 " + Path.Combine(s.Egress, "vm"), StringComparison.Ordinal),
            string.Join("\n", s.CallLines));
    }

    /// <summary>An existing <c>COMPOSE_FILE</c> with an ampersand or a bar in it (legal in a file name) is extended, not mangled by sed.</summary>
    [Fact]
    public async Task a_compose_file_with_sed_characters_in_it_is_extended_intact()
    {
        var s = NewScratch("COMPOSE_FILE=compose.yaml:a&b|c\\d.yaml\n");
        DeviceGid(s);

        (await RunAsync(s, "vm/setup.sh")).ShouldSucceed("run");

        Value(s, "COMPOSE_FILE").ShouldBe("compose.yaml:a&b|c\\d.yaml:compose.microvm.yaml");
    }

    // ---- build-images.sh ----------------------------------------------------------------------------------------

    /// <summary>
    /// It builds the runtime image, the guest image on it and the root image's builder, in that order, with docker, and its last line names the
    /// root image and the guest image's id.
    /// </summary>
    [Fact]
    public async Task build_images_builds_runtime_guest_and_root_with_docker_in_that_order()
    {
        var s = NewScratch();
        var sandbox = Path.Combine(s.Root, "sandbox");

        var run = await RunAsync(s, "vm/build-images.sh", sandbox);

        run.ShouldSucceed("build-images.sh");
        var builds = s.CallLines.Where(l => l.StartsWith("docker build", StringComparison.Ordinal)).ToList();
        builds.Count.ShouldBe(3, string.Join("\n", s.CallLines));
        builds[0].ShouldContain("-t meshstead-sandbox-runtime:local");
        builds[1].ShouldContain("--build-arg RUNTIME_IMAGE=meshstead-sandbox-runtime:local -t meshstead-guest-root:local");
        builds[2].ShouldContain("-t meshstead-root-builder:local");
        s.CallLines.ShouldContain("fetch.sh " + Path.Combine(sandbox, "vm"));
        run.Stdout.TrimEnd().Split('\n')[^1].ShouldBe($"build-images.sh: {sandbox}/vm/shared/root.img from aaaaaaaaaaaa");
    }

    /// <summary>The root image is copied out by a container with no network, running as the sandbox's number, into the shared folder; fetch.sh runs as that number too.</summary>
    [Fact]
    public async Task build_images_copies_out_as_the_sandbox_number()
    {
        var s = NewScratch();
        var sandbox = Path.Combine(s.Root, "sandbox");

        (await RunAsync(s, "vm/build-images.sh", sandbox)).ShouldSucceed("build-images.sh");

        var copy = s.CallLines.Where(l => l.StartsWith("docker run", StringComparison.Ordinal)).ShouldHaveSingleItem();
        copy.ShouldContain("--user 10002:10002");
        copy.ShouldContain("--network none");
        copy.ShouldContain($"-v {sandbox}/vm/shared:/dest ");
        s.CallLines.ShouldContain(l => l.StartsWith("setpriv --reuid=10002 --regid=10002 --clear-groups ", StringComparison.Ordinal) && l.Contains("fetch.sh", StringComparison.Ordinal));
    }

    /// <summary>The default path has no Podman: a podman that fails the run if called is never called.</summary>
    [Fact]
    public async Task build_images_never_calls_podman()
    {
        var s = NewScratch();
        Put(Path.Combine(s.Bin, "podman"), "#!/bin/bash\necho \"podman $*\" >> \"$CALLS\"\nexit 1\n", executable: true);

        (await RunAsync(s, "vm/build-images.sh", Path.Combine(s.Root, "sandbox"))).ShouldSucceed("build-images.sh");

        s.CallLines.ShouldNotContain(l => l.StartsWith("podman", StringComparison.Ordinal));
    }

    // ---- containers/build-runtime.sh ----------------------------------------------------------------------------

    /// <summary>The container backend's build: the runtime image and nothing more (no fetch, no guest image, no root image).</summary>
    [Fact]
    public async Task build_runtime_on_a_container_only_install_builds_the_runtime_image_only()
    {
        var s = NewScratch();

        (await RunAsync(s, "containers/build-runtime.sh")).ShouldSucceed("build-runtime.sh");

        var builds = s.CallLines.Where(l => l.StartsWith("podman build", StringComparison.Ordinal)).ToList();
        builds.ShouldHaveSingleItem().ShouldContain("-t meshstead-sandbox-runtime:local -f ");
        s.CallLines.ShouldNotContain(l => l.Contains("fetch.sh", StringComparison.Ordinal) || l.Contains("build-root.sh", StringComparison.Ordinal) || l.Contains("guest-root", StringComparison.Ordinal),
            "a container-only install fetched or built what only microVMs boot from");
    }

    // ---- the scripts themselves ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("containers/build-runtime.sh")]
    [InlineData("vm/setup.sh")]
    public async Task the_scripts_parse_and_are_executable(string script)
    {
        var path = Path.Combine(Repo, "deploy", script);
        (await Run.Async("/bin/bash", ["-n", path], TimeSpan.FromSeconds(30))).ShouldSucceed("bash -n " + script);
        File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute).ShouldBeTrue(script + " is not executable");
    }

    /// <summary>
    /// Shellcheck-clean. The shellcheck is the path in <c>MESHSTEAD_SHELLCHECK</c>, else <c>/usr/bin/shellcheck</c>. Without one this row is a
    /// recorded skip, which means it CANNOT FAIL on the test accounts (APPSVR2's has none) and the repository has no CI to run it: with
    /// <c>MESHSTEAD_REQUIRE_SHELLCHECK=1</c> a missing shellcheck FAILS the row instead. That is how it is enforced, by running it
    /// locally with the variable set and a shellcheck to hand (for example the <c>shellcheck-py</c> wheel in a virtual environment).
    /// </summary>
    [Fact]
    public async Task the_scripts_are_shellcheck_clean()
    {
        var shellcheck = Environment.GetEnvironmentVariable("MESHSTEAD_SHELLCHECK") ?? "/usr/bin/shellcheck";
        if (Environment.GetEnvironmentVariable("MESHSTEAD_REQUIRE_SHELLCHECK") == "1")
            File.Exists(shellcheck).ShouldBeTrue("MESHSTEAD_REQUIRE_SHELLCHECK=1 and there is no shellcheck at " + shellcheck + " (set MESHSTEAD_SHELLCHECK to its path).");
        else
            Assert.SkipUnless(File.Exists(shellcheck), "shellcheck is not installed here (set MESHSTEAD_SHELLCHECK to its path; MESHSTEAD_REQUIRE_SHELLCHECK=1 makes this a failure).");

        var run = await Run.Async(shellcheck, [Path.Combine(Repo, "deploy", "containers", "build-runtime.sh"), Path.Combine(Repo, "deploy", "vm", "setup.sh")], TimeSpan.FromSeconds(60));

        run.ShouldSucceed("shellcheck");
    }

    /// <summary>The guest image says which guest protocol its agent speaks, and it is this build's: root.json copies it for the doctor (check 5).</summary>
    [Fact]
    public void the_guest_image_label_is_this_builds_guest_protocol()
    {
        var dockerfile = File.ReadAllText(Path.Combine(Repo, "deploy", "vm", "guest-root.Dockerfile"));

        dockerfile.ShouldContain($"LABEL {RootImage.GuestProtocolLabel}=\"{GuestWire.Version.ToString(CultureInfo.InvariantCulture)}\"");
    }
}
