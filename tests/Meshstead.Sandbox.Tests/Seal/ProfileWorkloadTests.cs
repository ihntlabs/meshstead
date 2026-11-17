// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// Real installs and toolchains under the pinned seccomp profile, on real Podman: containers made by hand with the
/// profile file and an ordinary network (no install can run without one), because the profile must not be so tight that
/// npm, pip, git, apt or dotnet break. Needs the internet and a 929 MB image, so every row is skipped unless
/// MESHSTEAD_TEST_NETWORK=1 (see the README, "For contributors"). Versions are pinned, so a row changes only when the
/// profile or the runtime image does. Every row first checks that the profile is applied (<c>unshare -U true</c> is
/// refused), so no row can pass because the profile was left off.
/// </summary>
[Collection("podman")]
public sealed class ProfileWorkloadTests(PodmanFixture podman) : IAsyncLifetime
{
    private const string SkipReason =
        "Needs the internet (npm, PyPI, Debian, NuGet, mcr.microsoft.com) and a 929 MB image; set MESHSTEAD_TEST_NETWORK=1. Required in PRs that change the profile or the runtime image (D0 plan).";

    // The SDK image, by digest (pulled by the test when it is not in the store yet).
    private const string SdkImage =
        "mcr.microsoft.com/dotnet/sdk@sha256:ddbaedfc8b774389d91a511af08b77296f2c7a8d15d86f6214d2a87166933625";

    private const string WorkspacePath = "/workspace";
    private const long TmpfsBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan ExecLimit = TimeSpan.FromMinutes(10);

    private readonly string _prefix = podman.NewPrefix();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<string> _ids = [];
    private int _containers;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(ProfilePath, SeccompProfile.Embedded.Bytes.ToArray());
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _ids) await RemoveContainerAsync(id);
        var volumes = await podman.Docker.Volumes.ListAsync(new VolumesListParameters());
        foreach (var volume in (volumes.Volumes ?? []).Where(v => v.Name.StartsWith(_prefix + "-", StringComparison.Ordinal)))
            try { await podman.Docker.Volumes.RemoveAsync(volume.Name, force: true); }
            catch (DockerApiException) { }
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>
    /// Podman 5.7's API service answers 500 ("rootless netns: kill network process: permission denied") when it removes
    /// a container on the default network, after the container is already gone. The removal counts only when the
    /// container is no longer there.
    /// </summary>
    private async Task RemoveContainerAsync(string id)
    {
        try
        {
            await podman.Docker.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true });
        }
        catch (DockerContainerNotFoundException) { return; }
        catch (DockerApiException)
        {
            try { await podman.Docker.Containers.InspectContainerAsync(id); }
            catch (DockerContainerNotFoundException) { return; }
            throw;
        }
    }

    private string ProfilePath => Path.Combine(_folder, SeccompProfile.Embedded.FileName);

    private IList<string> SecurityOptions => ["no-new-privileges", "seccomp=" + ProfilePath];

    // ---------------------------------------------------------------------------------------------------- the rows

    [Fact]
    public async Task npm_installs_and_node_runs_scripts_workers_and_children_under_the_profile()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", SkipReason);
        var id = await StartAgentShapeAsync(PodmanFixture.Image);
        await RequireProfileAppliedAsync(id, "10001:10001");

        var install = await ExecAgentAsync(id,
            "npm init -y >/dev/null && npm install --no-audit --no-fund express@4.21.2 esbuild@0.24.0");
        install.Exit.ShouldBe(0, install.Describe("npm install"));

        var express = await ExecAgentAsync(id, """node -e 'require("express"); console.log("express loads")'""");
        express.Exit.ShouldBe(0, express.Describe("require express"));
        express.Lines.ShouldContain("express loads");

        // esbuild is a Go binary: the Go runtime's own clone calls run under the profile.
        var esbuild = await ExecAgentAsync(id, "npx esbuild --version");
        esbuild.Exit.ShouldBe(0, esbuild.Describe("npx esbuild --version"));
        esbuild.Lines.ShouldContain("0.24.0");

        // npm 11 runs no install script that was not approved: this is the one postinstall run under the profile.
        var rebuild = await ExecAgentAsync(id, "npm install-scripts approve esbuild && npm rebuild esbuild --foreground-scripts");
        rebuild.Exit.ShouldBe(0, rebuild.Describe("npm rebuild"));
        rebuild.Combined.ShouldContain("> node install.js");
        rebuild.Combined.ShouldContain("rebuilt dependencies successfully");

        var node = await ExecAgentAsync(id, """
cat > /workspace/probe.js <<'JS'
const { Worker } = require("node:worker_threads");
const fs = require("node:fs");
const { execFileSync } = require("node:child_process");
const worker = new Worker('require("node:worker_threads").parentPort.postMessage(6 * 7)', { eval: true });
worker.on("message", async (message) => {
  console.log("worker says " + message);
  const text = await fs.promises.readFile("/etc/os-release", "utf8");
  console.log("fs read " + (text.length > 0));
  console.log("child: " + execFileSync("sh", ["-c", "echo hi"]).toString().trim());
});
JS
UV_USE_IO_URING=1 node /workspace/probe.js
""");
        node.Exit.ShouldBe(0, node.Describe("node workers and children"));
        node.Lines.ShouldBe(["worker says 42", "fs read true", "child: hi"], node.Describe("node workers and children"));
    }

    [Fact]
    public async Task pip_installs_into_a_venv_and_a_process_pool_runs_under_the_profile()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", SkipReason);
        var id = await StartAgentShapeAsync(PodmanFixture.Image);
        await RequireProfileAppliedAsync(id, "10001:10001");

        var install = await ExecAgentAsync(id,
            "python3 -m venv /workspace/.venv && /workspace/.venv/bin/pip install -q requests==2.32.3 pyyaml==6.0.2");
        install.Exit.ShouldBe(0, install.Describe("venv and pip install"));

        // yaml.__with_libyaml__ is True only when PyYAML's C extension loaded.
        var imports = await ExecAgentAsync(id, """
/workspace/.venv/bin/python -c 'import requests, yaml; print("requests", requests.__version__, "yaml", yaml.__version__, yaml.__with_libyaml__)'
""");
        imports.Exit.ShouldBe(0, imports.Describe("import requests and yaml"));
        imports.Lines.ShouldContain("requests 2.32.3 yaml 6.0.2 True");

        var pool = await ExecAgentAsync(id, """
python3 - <<'PY'
import concurrent.futures
if __name__ == "__main__":
    with concurrent.futures.ProcessPoolExecutor(4) as pool:
        print("pool", sum(pool.map(abs, range(-5, 5))))
PY
""");
        pool.Exit.ShouldBe(0, pool.Describe("process pool"));
        pool.Lines.ShouldContain("pool 25");
    }

    [Fact]
    public async Task git_commits_clones_and_packs_under_the_profile()
    {
        // Offline, but behind the same skip: the class shares one switch.
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", SkipReason);
        var id = await StartAgentShapeAsync(PodmanFixture.Image);
        await RequireProfileAppliedAsync(id, "10001:10001");

        var git = await ExecAgentAsync(id, """
set -e
git init -q /workspace/r
cd /workspace/r
echo a > f
git add f
git -c user.name=tester -c user.email=tester@example.invalid commit -q -m one
cd /workspace
git clone -q file:///workspace/r r2
git -C r2 gc -q
echo "gc rc=$?"
git -C r2 log --oneline | wc -l
ls r2/.git/objects/pack/*.pack | wc -l
""");
        git.Exit.ShouldBe(0, git.Describe("git commit, clone and gc"));
        git.Lines.ShouldBe(["gc rc=0", "1", "1"], git.Describe("git commit, clone and gc"));
    }

    [Fact]
    public async Task root_apt_get_installs_packages_under_the_profile()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", SkipReason);
        var id = await StartInstallShapeAsync();
        await RequireProfileAppliedAsync(id, "0:0");

        // None of the three is in the runtime image, so the install below is a real one.
        var before = await ExecAsync(id, "0:0", "command -v tree sqlite3 file");
        before.Exit.ShouldNotBe(0, before.Describe("command -v before the install"));
        before.Stdout.Trim().ShouldBeEmpty(before.Describe("command -v before the install"));

        var install = await ExecAsync(id, "0:0",
            "apt-get update -qq && apt-get install -y -qq --no-install-recommends tree sqlite3 file");
        install.Exit.ShouldBe(0, install.Describe("apt-get install"));
        install.Stdout.ShouldContain("Setting up tree");
        install.Stdout.ShouldContain("Processing triggers for libc-bin");

        foreach (var command in new[] { "tree --version", "sqlite3 --version", "file /bin/sh" })
        {
            var run = await ExecAsync(id, "0:0", command);
            run.Exit.ShouldBe(0, run.Describe(command));
        }
    }

    [Fact]
    public async Task dotnet_restores_and_builds_under_the_profile()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", SkipReason);
        await EnsureImageAsync(SdkImage);
        var id = await StartAgentShapeAsync(SdkImage);
        await RequireProfileAppliedAsync(id, "10001:10001");

        // The runtime image has no SDK, so this is how D0 covers "a dotnet build": the SDK image under the same flags.
        var build = await ExecAgentAsync(id, """
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
dotnet new console -o app && dotnet add app package Humanizer.Core --version 2.14.1 && dotnet build app -nologo -v q && dotnet run --project app --no-build
""");
        build.Exit.ShouldBe(0, build.Describe("dotnet new, add package, build and run"));
        build.Lines.ShouldContain("Hello, World!");

        // The package came through the restore, into the user's own NuGet folder.
        var restored = await ExecAgentAsync(id, "ls /workspace/.nuget/packages/humanizer.core");
        restored.Exit.ShouldBe(0, restored.Describe("restored package folder"));
        restored.Lines.ShouldContain("2.14.1");
    }

    // Needs no internet, so it is not behind the skip: "whatever the capabilities" is a property of the profile.
    [Fact]
    public async Task root_with_sys_admin_mounts_a_tmpfs_under_podmans_default_profile_but_not_under_the_pinned_one()
    {
        const string mount = """
python3 -I - <<'PY'
import ctypes, errno
libc = ctypes.CDLL(None, use_errno=True)
result = libc.mount(b"none", b"/mnt", b"tmpfs", 0, None)
print("mount tmpfs as 0:0 with SYS_ADMIN: " + ("allowed" if result == 0 else "refused " + errno.errorcode[ctypes.get_errno()]))
PY
""";
        // Neither shape is the product's: the capability exists only to give the call what it would otherwise lack.
        var pinned = await StartAsync("mount-pinned", PodmanFixture.Image, "0:0", capAdd: ["SYS_ADMIN"], readOnlyRoot: true, SecurityOptions, network: "none");
        await RequireProfileAppliedAsync(pinned, "0:0");
        var refused = await ExecAsync(pinned, "0:0", mount);
        refused.Exit.ShouldBe(0, refused.Describe("mount probe, pinned profile"));
        refused.Lines.ShouldBe(["mount tmpfs as 0:0 with SYS_ADMIN: refused EPERM"], refused.Describe("mount probe, pinned profile"));

        // Control: the same container under Podman's own default profile (no seccomp entry) mounts it.
        var control = await StartAsync("mount-default", PodmanFixture.Image, "0:0", capAdd: ["SYS_ADMIN"], readOnlyRoot: true, ["no-new-privileges"], network: "none");
        var allowed = await ExecAsync(control, "0:0", mount);
        allowed.Exit.ShouldBe(0, allowed.Describe("mount probe, default profile"));
        allowed.Lines.ShouldBe(["mount tmpfs as 0:0 with SYS_ADMIN: allowed"], allowed.Describe("mount probe, default profile"));
    }

    // ----------------------------------------------------------------------------------------------- the two shapes

    /// <summary>
    /// The sealed shape, with a network: 10001:10001, read-only root, every capability dropped, no-new-privileges and the
    /// profile, an init process, /tmp as a 512 MiB tmpfs, HOME=/workspace, its own volume at /workspace, no limits.
    /// </summary>
    private Task<string> StartAgentShapeAsync(string image) =>
        StartAsync("agent", image, "10001:10001", capAdd: [], readOnlyRoot: true, SecurityOptions);

    /// <summary>D1's install exec: 0:0, the six capabilities, a writable root, no-new-privileges and the profile.</summary>
    private Task<string> StartInstallShapeAsync() =>
        StartAsync("install", PodmanFixture.Image, "0:0",
            capAdd: ["CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "SETUID", "SETGID"], readOnlyRoot: false, SecurityOptions, withWorkspace: false);

    private async Task<string> StartAsync(string role, string image, string user, string[] capAdd, bool readOnlyRoot,
        IList<string> securityOptions, bool withWorkspace = true, string network = "")
    {
        var name = $"{_prefix}-{role}{_containers++}";
        var host = new HostConfig
        {
            NetworkMode = network,   // "" is the engine's default network
            Privileged = false,
            ReadonlyRootfs = readOnlyRoot,
            CapDrop = ["ALL"],
            CapAdd = capAdd,
            SecurityOpt = securityOptions,
        };
        if (withWorkspace)
        {
            host.Init = true;
            host.Tmpfs = new Dictionary<string, string> { ["/tmp"] = "size=" + TmpfsBytes };
            host.Mounts = [new Mount { Type = "volume", Source = $"{_prefix}-{role}-workspace", Target = WorkspacePath, ReadOnly = false }];
        }
        var created = await podman.Docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = name,
            Image = image,
            User = user,
            Cmd = ["tail", "-f", "/dev/null"],
            WorkingDir = withWorkspace ? WorkspacePath : "/",
            Env = withWorkspace ? ["HOME=" + WorkspacePath] : [],
            HostConfig = host,
        });
        _ids.Add(created.ID);
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        return created.ID;
    }

    /// <summary>Pulls the image by its digest when the store does not have it yet.</summary>
    private async Task EnsureImageAsync(string reference)
    {
        try
        {
            await podman.Docker.Images.InspectImageAsync(reference);
            return;
        }
        catch (DockerImageNotFoundException) { }

        var at = reference.IndexOf('@', StringComparison.Ordinal);
        var errors = new List<string>();
        await podman.Docker.Images.CreateImageAsync(
            new ImagesCreateParameters { FromImage = reference[..at], Tag = reference[(at + 1)..] }, null, new PullErrors(errors));
        lock (errors)
            errors.ShouldBeEmpty("Pulling " + reference + " failed: " + string.Join("; ", errors));
        (await podman.Docker.Images.InspectImageAsync(reference)).ShouldNotBeNull();
    }

    /// <summary>Synchronous, so every error is in the list when the pull call returns.</summary>
    private sealed class PullErrors(List<string> errors) : IProgress<JSONMessage>
    {
        public void Report(JSONMessage value)
        {
            if (value.Error?.Message is { Length: > 0 } message) lock (errors) errors.Add(message);
        }
    }

    // ----------------------------------------------------------------------------------------------------- helpers

    /// <summary>
    /// <c>unshare -U true</c> must be refused, so a row cannot pass because the profile was not applied. Run first, in
    /// every row.
    /// </summary>
    private async Task RequireProfileAppliedAsync(string id, string user)
    {
        var unshare = await ExecAsync(id, user, "unshare -U true");
        unshare.Exit.ShouldNotBe(0, unshare.Describe("unshare -U true (the profile is not applied)"));
        unshare.Stderr.ShouldContain("Operation not permitted", Case.Sensitive, unshare.Describe("unshare -U true"));
    }

    private Task<ExecResult> ExecAgentAsync(string id, string script) => ExecAsync(id, "10001:10001", script);

    private async Task<ExecResult> ExecAsync(string id, string user, string script)
    {
        using var limit = new CancellationTokenSource(ExecLimit);
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = user,
            Cmd = ["sh", "-c", script],
        }, limit.Token);
        string stdout, stderr;
        using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters(), limit.Token))
            (stdout, stderr) = await stream.ReadOutputToEndAsync(limit.Token);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var inspect = await podman.Docker.Exec.InspectContainerExecAsync(exec.ID, limit.Token);
            if (!inspect.Running) return new ExecResult(inspect.ExitCode ?? -1, stdout, stderr);
            await Task.Delay(50, limit.Token);
        }
        throw new TimeoutException("The exec did not end.");
    }

    private sealed record ExecResult(long Exit, string Stdout, string Stderr)
    {
        public string Combined => Stdout + "\n" + Stderr;

        /// <summary>Stdout's lines, trimmed, without the empty ones.</summary>
        public string[] Lines => Stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        public string Describe(string what)
        {
            var text = new StringBuilder().Append(what).Append(": exit ").Append(Exit)
                .Append("\n--- stdout ---\n").Append(Tail(Stdout)).Append("\n--- stderr ---\n").Append(Tail(Stderr));
            return text.ToString();
        }

        private static string Tail(string text) => text.Length <= 4000 ? text : "..." + text[^4000..];
    }
}
