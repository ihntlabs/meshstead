// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The one runtime image, as the workspace containers will run it: a real build (the fixture's) and containers made by hand
/// with a person's own workspace's shape, which W2 gives the sandbox service: user 0:0, every capability dropped but the
/// seven, the pinned seccomp profile, no <c>no-new-privileges</c>, a writable root, no network interface, and the
/// environment the proxy and tool settings come in. Every command runs as 10001, as the service will run it, through
/// <c>bash --noprofile --norc -c</c>. Nothing here reaches the internet: packages are a local wheel, a local tarball and a
/// local .deb.
/// </summary>
[Collection("podman")]
public sealed class RuntimeImageTests(PodmanFixture podman) : IAsyncLifetime
{
    private const string WorkspacePath = "/workspace";
    private const string Proxy = "http://127.0.0.1:3128";
    private static readonly TimeSpan ExecLimit = TimeSpan.FromMinutes(5);

    private readonly string _prefix = podman.NewPrefix();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
    private int _containers;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(ProfilePath, SeccompProfile.Embedded.Bytes.ToArray());
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await podman.RemoveAllAsync(_prefix);
        Directory.Delete(_folder, recursive: true);
    }

    private string ProfilePath => Path.Combine(_folder, SeccompProfile.Embedded.FileName);

    // ----------------------------------------------------------------------------------------------------- the rows

    /// <summary>Each tool starts and does a little real work, as the agent: the .NET SDK needs ICU, the compiler needs its headers.</summary>
    [Theory]
    [InlineData("dotnet --version", "10.")]
    [InlineData("pnpm --version", "12.21.0")]
    [InlineData("uv --version", "uv ")]
    [InlineData("rg --version", "ripgrep ")]
    [InlineData("sqlite3 :memory: 'select 6 * 7'", "42")]
    [InlineData("""printf '#include <stdio.h>\nint main(void){puts("built");return 0;}\n' > /tmp/t.c && gcc /tmp/t.c -o /tmp/t && /tmp/t""", "built")]
    [InlineData("mise --version", "linux-")]
    [InlineData("socat -V", "socat by ")]
    [InlineData("gh --version", "gh version 2.105.0")]
    [InlineData("/usr/local/libexec/meshstead/gh --version", "gh version 2.105.0")]
    [InlineData("node --version", "v24.")]
    [InlineData("python3 --version && git --version && jq --version && curl --version", "Python 3.")]
    public async Task the_image_has_its_toolchains(string command, string expected)
    {
        var id = await StartAsync();
        var run = await ExecAsync(id, "10001:10001", command);
        run.Exit.ShouldBe(0, run.Describe(command));
        run.Stdout.ShouldContain(expected, Case.Sensitive, run.Describe(command));
    }

    /// <summary>
    /// gh is two files, both root's: the wrapper on PATH, which decides only the settings gh runs with, and the real gh beside the other
    /// helpers. The agent can write neither, nor replace one; and with no account for the command the wrapper says so and exits 4.
    /// </summary>
    [Fact]
    public async Task gh_is_a_wrapper_and_the_real_one_both_roots()
    {
        var id = await StartAsync();

        var run = await ExecAsync(id, "10001:10001", """
command -v gh
stat -c '%a %U:%G %n' /usr/local/bin/gh /usr/local/libexec/meshstead/gh /usr/local/libexec/meshstead
head -n 1 /usr/local/bin/gh
for f in /usr/local/bin/gh /usr/local/libexec/meshstead/gh; do
  (echo x >> "$f") 2>/dev/null && echo "written $f"
  mv "$f" "$f.old" 2>/dev/null && echo "moved $f"
done
gh pr list
echo "exit $?"
""");

        run.Stdout.ShouldBe("""
/usr/local/bin/gh
755 root:root /usr/local/bin/gh
755 root:root /usr/local/libexec/meshstead/gh
755 root:root /usr/local/libexec/meshstead
#!/bin/sh
exit 4

""".ReplaceLineEndings("\n"));
        run.Stderr.ShouldBe("GitHub isn't available to this command. The person you're answering may not have connected it (Settings > Connections), or this message can't use it. Don't ask for a token here.\n");
    }

    /// <summary>
    /// What an agent must not be able to change, and what apt must be: the sudoers file and its syntax, the apt settings, every
    /// source over https (apt needs only CONNECT to 443), the two apt proxy lines as apt itself reads them, and the scripts
    /// root runs.
    /// </summary>
    [Fact]
    public async Task the_apt_and_sudo_files_are_root_owned_and_strict()
    {
        var id = await StartAsync();

        var modes = await ExecAsync(id, "10001:10001", """
stat -c '%a %U:%G %n' /etc/sudoers.d/agent /etc/apt/apt.conf.d/95meshstead-proxy /etc/apt/apt.conf.d/96meshstead-record \
  /usr/sbin/policy-rc.d /usr/local/libexec/meshstead /usr/local/libexec/meshstead/record-packages /usr/local/libexec/meshstead/replay-packages \
  /etc/hosts /etc/hostname /etc/pip.conf /usr/local/etc/npmrc /etc/meshstead/base-packages.txt
""");
        modes.Exit.ShouldBe(0, modes.Describe("stat"));
        modes.Lines.ShouldBe(
        [
            "440 root:root /etc/sudoers.d/agent",
            "644 root:root /etc/apt/apt.conf.d/95meshstead-proxy",
            "644 root:root /etc/apt/apt.conf.d/96meshstead-record",
            "755 root:root /usr/sbin/policy-rc.d",
            "755 root:root /usr/local/libexec/meshstead",
            "755 root:root /usr/local/libexec/meshstead/record-packages",
            "755 root:root /usr/local/libexec/meshstead/replay-packages",
            "644 root:root /etc/hosts",
            "644 root:root /etc/hostname",
            "644 root:root /etc/pip.conf",
            "644 root:root /usr/local/etc/npmrc",
            "644 root:root /etc/meshstead/base-packages.txt",
        ], modes.Describe("stat"));

        var writable = await ExecAsync(id, "10001:10001", "find /etc/apt /etc/sudoers.d /etc/sudoers /usr/local/libexec/meshstead -writable");
        writable.Stdout.Trim().ShouldBeEmpty(writable.Describe("what 10001 can write under /etc/apt, sudoers and the scripts"));

        // The agent owns exactly one folder outside /workspace in the image: the empty folder its nested containers' store goes in (a
        // machine's, in the writable layer); widening that is a reviewed change. pip's two system folders are root's in the image; a
        // person's own workspace is given them at start (SystemPathsTests), never a room's.
        var owned = await ExecAsync(id, "10001:10001",
            "find / -xdev \\( -user 10001 -o -group 10001 \\) -not -path /workspace -not -path '/workspace/*' 2>/dev/null | LC_ALL=C sort");
        owned.Lines.ShouldBe(["/var/lib/meshstead-containers"], owned.Describe("what 10001 owns outside /workspace"));

        var syntax = await ExecAsync(id, "0:0", "visudo -c");
        syntax.Exit.ShouldBe(0, syntax.Describe("visudo -c"));

        var sources = await ExecAsync(id, "10001:10001", """
grep -hE '^URIs:' /etc/apt/sources.list.d/*.sources; echo "--"; ls /etc/apt/sources.list 2>&1; grep -rhE '^deb' /etc/apt/sources.list.d 2>/dev/null
""");
        var listed = sources.Lines.TakeWhile(l => l != "--").ToArray();
        listed.ShouldNotBeEmpty(sources.Describe("the apt sources"));
        listed.ShouldAllBe(l => l.StartsWith("URIs: https://", StringComparison.Ordinal), sources.Describe("the apt sources"));
        sources.Stdout.ShouldNotContain("http://deb", Case.Sensitive, customMessage: sources.Describe("the apt sources"));

        var proxy = await ExecAsync(id, "10001:10001", "apt-config dump | grep -i '::proxy '");
        proxy.Lines.Order().ToArray().ShouldBe(
            ["Acquire::http::Proxy \"" + Proxy + "\";", "Acquire::https::Proxy \"" + Proxy + "\";"], proxy.Describe("apt's proxy settings"));

        var policy = await ExecAsync(id, "10001:10001", "/usr/sbin/policy-rc.d; echo $?");
        policy.Lines.ShouldBe(["101"], policy.Describe("policy-rc.d"));
    }

    /// <summary>
    /// <c>sudo</c> drops the environment, so a sudo'd npm, pip, curl or git would have no proxy and no network: the sudoers file
    /// keeps the variables a command must see. Plain <c>sudo</c> and <c>sudo -i</c>: every name and value, and then the two tools
    /// that matter, which must reach the proxy (a stand-in on 127.0.0.1:3128 that logs what it is asked to <c>CONNECT</c> to and refuses).
    /// </summary>
    [Theory]
    [InlineData("sudo -n ")]
    [InlineData("sudo -n -i ")]
    public async Task sudo_keeps_the_proxy_variables(string sudo)
    {
        var id = await StartAsync();
        // The caller's own hostile variables must not cross sudo: only the ten kept names do.
        var seen = await ExecAsync(id, "10001:10001",
            "LD_PRELOAD=/x PYTHONPATH=/x NODE_OPTIONS=--no-deprecation BASH_ENV=/dev/null PERL5LIB=/x LD_LIBRARY_PATH=/x " + sudo + "env");
        seen.Exit.ShouldBe(0, seen.Describe(sudo + "env"));
        var env = seen.Lines.Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
        foreach (var (name, value) in WorkspaceEnvironment.Where(e => e.Key is not ("HOME" or "PATH" or "LANG" or "TZ")))
            env.GetValueOrDefault(name).ShouldBe(value, $"{name} under `{sudo}env`\n" + seen.Describe(sudo + "env"));
        // And nothing else of the caller's: only the kept names, and what sudo and a login shell set themselves.
        string[] sudoOwn = ["_", "HOSTNAME", "LOGNAME", "MAIL", "PWD", "SHELL", "SHLVL", "SUDO_COMMAND", "SUDO_GID", "SUDO_HOME", "SUDO_UID", "SUDO_USER", "TERM", "USER"];
        env.Keys.Except(WorkspaceEnvironment.Keys).Except(sudoOwn).ShouldBeEmpty(seen.Describe(sudo + "env"));

        var stub = await ExecAsync(id, "10001:10001", """
cat > /tmp/proxy.py <<'PY'
import socket
s = socket.socket()
s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
s.bind(('127.0.0.1', 3128))
s.listen(16)
while True:
    c, _ = s.accept()
    try:
        c.settimeout(3)
        line = c.recv(4096).split(b'\r\n')[0].decode('ascii', 'replace')
        if line.startswith('CONNECT '):
            open('/tmp/proxy.log', 'a').write(line + '\n')
        c.sendall(b'HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n')
    except Exception:
        pass
    c.close()
PY
nohup python3 /tmp/proxy.py > /dev/null 2>&1 &
for i in $(seq 50); do (echo > /dev/tcp/127.0.0.1/3128) 2>/dev/null && break; sleep 0.1; done
""");
        stub.Exit.ShouldBe(0, stub.Describe("start the stand-in proxy"));

        // Both are refused, so both fail: the proof is that each asked the proxy, as root, for its own host.
        await ExecAsync(id, "10001:10001", sudo + "npm view owtest-nonexistent --fetch-retries=0 --fetch-timeout=5000");
        await ExecAsync(id, "10001:10001", sudo + "pip download --no-deps --retries 0 --timeout 5 -d /tmp/dl owtest-nonexistent");
        var log = await ExecAsync(id, "10001:10001", "cat /tmp/proxy.log");
        log.Lines.ShouldContain("CONNECT registry.npmjs.org:443 HTTP/1.1", log.Describe("what the proxy was asked: npm"));
        log.Lines.ShouldContain(l => l.StartsWith("CONNECT pypi.org:443 ", StringComparison.Ordinal), log.Describe("what the proxy was asked: pip"));
    }

    /// <summary>
    /// <c>pip install</c> and <c>npm install -g</c> under sudo work in a container of a person's own workspace's shape. The stock image
    /// refuses pip (PEP 668), and the container's environment sets <c>PYTHONNOUSERSITE=1</c>, which takes away pip's way out (a user
    /// install). The same typed by the agent, without sudo, needs the two folders the sandbox gives a person's own workspace at start,
    /// so it is tested through the sandbox's own path (<c>SystemPathsTests</c>), not in a container made by hand here. Local files only:
    /// a wheel built here and a tarball packed here.
    /// </summary>
    [Theory]
    [InlineData("sudo -n ", "sudo")]
    public async Task pip_install_and_npm_global_work_as_typed_under_sudo(string asUser, string name)
    {
        var id = await StartAsync();
        var make = await ExecAsync(id, "10001:10001", """
mkdir -p /tmp/w/NAMEpkg && cd /tmp/w
python3 - <<'PY'
import zipfile
with zipfile.ZipFile('owNAME-1.0-py3-none-any.whl', 'w') as z:
    z.writestr('owNAME.py', 'answer = 42\ndef main():\n    print("script ran")\n')
    z.writestr('owNAME-1.0.dist-info/entry_points.txt', '[console_scripts]\nowNAMEpy = owNAME:main\n')
    z.writestr('owNAME-1.0.dist-info/METADATA', 'Metadata-Version: 2.1\nName: owNAME\nVersion: 1.0\n')
    z.writestr('owNAME-1.0.dist-info/WHEEL', 'Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n')
    z.writestr('owNAME-1.0.dist-info/RECORD', '')
PY
cd NAMEpkg
printf '{"name":"owNAMEtool","version":"1.0.0","bin":{"owNAMEtool":"cli.js"}}' > package.json
printf '#!/usr/bin/env node\nconsole.log("tool ran")\n' > cli.js && chmod +x cli.js
npm pack --silent && mv *.tgz ..
""".Replace("NAME", name));
        make.Exit.ShouldBe(0, make.Describe("make a wheel and a tarball"));

        var pip = await ExecAsync(id, "10001:10001", $"cd /tmp/w && {asUser}pip install ./ow{name}-1.0-py3-none-any.whl");
        pip.Exit.ShouldBe(0, pip.Describe("pip install"));
        var imported = await ExecAsync(id, "10001:10001", $"python3 -c 'import ow{name}; print(ow{name}.answer)' && ow{name}py");
        imported.Lines.ShouldBe(["42", "script ran"], imported.Describe("import the installed wheel and run its console script"));

        var npm = await ExecAsync(id, "10001:10001", $"cd /tmp/w && {asUser}npm install -g ./ow{name}tool-1.0.0.tgz");
        npm.Exit.ShouldBe(0, npm.Describe("npm install -g"));
        var tool = await ExecAsync(id, "10001:10001", $"ow{name}tool; ls -d /workspace/.npm-global/lib/node_modules/ow{name}tool");
        tool.Lines.ShouldBe(["tool ran", $"/workspace/.npm-global/lib/node_modules/ow{name}tool"], tool.Describe("run the installed tool, find it under /workspace"));
    }

    /// <summary>
    /// The list a workspace keeps: an install made by hand (a local .deb: no network) lands in
    /// /workspace/.meshstead/packages.txt, alone (not one package of the image's own), the folder and file belong to the
    /// agent, and a removal takes it off again.
    /// </summary>
    [Fact]
    public async Task the_package_list_holds_what_was_installed_by_hand_and_belongs_to_the_agent()
    {
        var id = await StartAsync();
        var build = await ExecAsync(id, "10001:10001", """
mkdir -p /tmp/deb/DEBIAN && cd /tmp/deb/..
printf 'Package: owhello\nVersion: 1.0\nArchitecture: all\nMaintainer: test <test@example.invalid>\nDescription: test\n' > deb/DEBIAN/control
dpkg-deb --build deb owhello_1.0_all.deb
""");
        build.Exit.ShouldBe(0, build.Describe("build a .deb"));

        var install = await ExecAsync(id, "10001:10001", "cd /tmp && sudo -n apt-get install -y -q ./owhello_1.0_all.deb");
        install.Exit.ShouldBe(0, install.Describe("apt-get install ./owhello_1.0_all.deb"));
        var list = await ExecAsync(id, "10001:10001",
            "cat /workspace/.meshstead/packages.txt; stat -c '%U %a %n' /workspace/.meshstead /workspace/.meshstead/packages.txt");
        list.Lines.ShouldBe(["owhello", "agent 755 /workspace/.meshstead", "agent 644 /workspace/.meshstead/packages.txt"], list.Describe("the list"));

        var remove = await ExecAsync(id, "10001:10001", "sudo -n apt-get remove -y -q owhello && wc -c < /workspace/.meshstead/packages.txt");
        remove.Exit.ShouldBe(0, remove.Describe("apt-get remove owhello"));
        remove.Lines.Last().ShouldBe("0", remove.Describe("the list after the removal"));
    }

    /// <summary>
    /// The two fixed files the service binds read-only over the engine's, which root could otherwise write onto the host:
    /// with them and the host name <c>localhost</c>, <c>sudo</c> says nothing (without a match it warns "unable to resolve
    /// host" on every call), and the name in <c>/etc/hostname</c> is the container's own.
    /// </summary>
    [Fact]
    public async Task the_fixed_hosts_and_hostname_files_leave_sudo_quiet_and_the_name_matching()
    {
        var deploy = Path.Combine(PodmanFixture.RepoRoot(), "deploy", "workspace");
        var hosts = Path.Combine(_folder, "hosts");
        var hostname = Path.Combine(_folder, "hostname");
        File.Copy(Path.Combine(deploy, "hosts"), hosts);
        File.Copy(Path.Combine(deploy, "hostname"), hostname);
        var id = await StartAsync(binds: [$"{hosts}:/etc/hosts:ro", $"{hostname}:/etc/hostname:ro"]);

        var sudo = await ExecAsync(id, "10001:10001", "sudo -n true");
        sudo.Exit.ShouldBe(0, sudo.Describe("sudo true"));
        sudo.Stderr.ShouldBeEmpty(sudo.Describe("sudo true"));
        sudo.Stdout.ShouldBeEmpty(sudo.Describe("sudo true"));

        var names = await ExecAsync(id, "10001:10001", "hostname; cat /etc/hostname; getent hosts localhost");
        names.Lines.Take(2).ShouldBe(["localhost", "localhost"], names.Describe("the host name and /etc/hostname"));
        names.Lines.ShouldContain(l => l.StartsWith("127.0.0.1", StringComparison.Ordinal) || l.StartsWith("::1", StringComparison.Ordinal),
            names.Describe("getent hosts localhost"));
    }

    /// <summary>
    /// Rootless Podman for containers inside a machine (the agent-machine plan; nothing runs it until an admin turns it on): the
    /// label the service will check, <c>newuidmap</c> and <c>newgidmap</c> with file capabilities and no setuid bit (the
    /// setuid-root copy cannot write a nested map without <c>SYS_ADMIN</c>), the agent's sub-id range inside the container's
    /// own map, the settings files root-owned, the store's folder the agent's and empty, and no Docker tools.
    /// </summary>
    [Fact]
    public async Task the_image_carries_rootless_podman_for_machines()
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        image.Config.Labels.ShouldContainKeyAndValue("meshstead.containers", "1");

        var id = await StartAsync();
        var files = await ExecAsync(id, "10001:10001", """
stat -c '%a %U:%G %n' /etc/containers/containers.conf /etc/containers/storage.conf /usr/local/libexec/meshstead/crun-nokeyring \
  /var/lib/meshstead-containers /usr/bin/newuidmap /usr/bin/newgidmap
cat /etc/subuid /etc/subgid
getcap /usr/bin/newuidmap /usr/bin/newgidmap
ls -A /var/lib/meshstead-containers | wc -l
""");
        files.Exit.ShouldBe(0, files.Describe("the machine files"));
        files.Lines.ShouldBe(
        [
            "644 root:root /etc/containers/containers.conf",
            "644 root:root /etc/containers/storage.conf",
            "755 root:root /usr/local/libexec/meshstead/crun-nokeyring",
            "755 agent:agent /var/lib/meshstead-containers",
            "755 root:root /usr/bin/newuidmap",
            "755 root:root /usr/bin/newgidmap",
            "agent:20000:40000",
            "agent:20000:40000",
            "/usr/bin/newuidmap cap_setuid=ep",
            "/usr/bin/newgidmap cap_setgid=ep",
            "0",
        ], files.Describe("the machine files"));

        var tools = await ExecAsync(id, "10001:10001",
            "podman --version; podman-compose --version 2>/dev/null | grep -c '^podman-compose version'; command -v docker docker-compose buildah || echo none");
        // The major version only: apt is not pinned, and a point or security release must not turn this red.
        tools.Lines.Length.ShouldBe(3, tools.Describe("the container tools"));
        tools.Lines[0].ShouldStartWith("podman version 5.", customMessage: tools.Describe("the container tools"));
        tools.Lines[1..].ShouldBe(["1", "none"], tools.Describe("the container tools"));
    }

    /// <summary>
    /// Every setuid or setgid file and every file with capabilities in the image, by name: a package that adds one (passt, fuse3)
    /// must show here as a reviewed change, never arrive silently. The two file-capability helpers are the machine's
    /// (<see cref="the_image_carries_rootless_podman_for_machines"/>); the one setuid program is sudo (the others are stripped at build).
    /// </summary>
    [Fact]
    public async Task the_privileged_files_are_exactly_these()
    {
        var id = await StartAsync();
        // sudo alone, setuid root (Task 6 review, finding 1): Debian's other setuid and setgid programs are stripped, and a room machine
        // covers sudo itself. No setgid file at all.
        var setid = await ExecAsync(id, "10001:10001", "find / -xdev -perm /4000 -type f 2>/dev/null | LC_ALL=C sort; echo --; find / -xdev -perm /2000 -type f 2>/dev/null | LC_ALL=C sort; stat -c '%a %U %n' /usr/bin/sudo");
        setid.Lines.ShouldBe(["/usr/bin/sudo", "--", "4755 root /usr/bin/sudo"], setid.Describe("the setuid and setgid files"));

        // Every file of the image's own file system (-xdev leaves out /proc, /sys, /dev, /tmp and /workspace), as for the setuid scan.
        var caps = await ExecAsync(id, "10001:10001",
            "find / -xdev -type f -print0 2>/dev/null | xargs -0 getcap 2>/dev/null | LC_ALL=C sort");
        caps.Lines.ShouldBe(["/usr/bin/newgidmap cap_setgid=ep", "/usr/bin/newuidmap cap_setuid=ep"], caps.Describe("the files with capabilities"));
    }

    /// <summary>
    /// Every system path of the image belongs to root (agent-machine plan, Task 6a): the label the sandbox reads before it gives a room a
    /// writable root or a person's own workspace its two pip folders; <c>/usr/local/bin</c>, <c>/usr/local/sbin</c>, Python's
    /// <c>/usr/local</c> folder and its purelib (= platlib) folder root's and 0755; the agent in no group but its own (the folders
    /// may be <c>staff</c>'s on another Debian); and the root-owned script the sandbox runs to give the two folders.
    /// </summary>
    [Fact]
    public async Task the_images_system_paths_belong_to_root()
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        image.Config.Labels.ShouldContainKeyAndValue(SealFlags.SystemPathsLabel, SealFlags.SystemPathsRoot);

        var id = await StartAsync();
        var paths = await ExecAsync(id, "10001:10001", """
purelib=$(python3 -I -S -c 'import sysconfig; print(sysconfig.get_path("purelib"))')
platlib=$(python3 -I -S -c 'import sysconfig; print(sysconfig.get_path("platlib"))')
stat -c '%u:%g %a %n' /usr/local/bin /usr/local/sbin /usr/local/lib/python3.13 "$purelib" "$platlib" /usr/local/libexec/meshstead/agent-dirs
stat -c '%u %n' "$purelib/.meshstead-keep"
id -G agent
""");
        paths.Exit.ShouldBe(0, paths.Describe("the system paths"));
        paths.Lines.ShouldBe(
        [
            "0:0 755 /usr/local/bin",
            "0:0 755 /usr/local/sbin",
            "0:0 755 /usr/local/lib/python3.13",
            "0:0 755 /usr/local/lib/python3.13/dist-packages",
            "0:0 755 /usr/local/lib/python3.13/dist-packages",
            "0:0 755 /usr/local/libexec/meshstead/agent-dirs",
            "0 /usr/local/lib/python3.13/dist-packages/.meshstead-keep",
            "10001",
        ], paths.Describe("the system paths"));
    }

    /// <summary>
    /// The seal compares a container's whole environment and reads only <c>PATH=</c> from the image, so the image sets nothing
    /// else, and its PATH keeps the system folders first (a file in /workspace cannot shadow a system command) and then names
    /// the workspace's tool folders.
    /// </summary>
    [Fact]
    public async Task the_image_sets_only_PATH_and_the_workspace_tool_folders_follow_the_system_ones()
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        image.Config.Labels.ShouldContainKeyAndValue("meshstead.workspace-image", "1");
        image.Config.Env.Count.ShouldBe(1, string.Join(", ", image.Config.Env.Select(e => e[..Math.Min(e.IndexOf('='), e.Length)])));
        image.Config.Env[0].ShouldStartWith("PATH=");
        image.Config.User.ShouldBe("10001:10001");

        var path = image.Config.Env[0]["PATH=".Length..].Split(':');
        path.ShouldBe(
        [
            "/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin",
            "/workspace/.local/bin", "/workspace/.npm-global/bin", "/workspace/.local/share/mise/shims", "/workspace/.dotnet/tools",
        ]);
    }

    // ----------------------------------------------------------------------------------------------------- helpers

    /// <summary>The environment a person's workspace container will have: the seal's four, the proxy and the tool settings.</summary>
    private static readonly Dictionary<string, string> WorkspaceEnvironment = new()
    {
        ["HOME"] = WorkspacePath, ["LANG"] = "C.UTF-8", ["TZ"] = "UTC", ["PATH"] = "",
        ["HTTP_PROXY"] = Proxy, ["HTTPS_PROXY"] = Proxy, ["http_proxy"] = Proxy, ["https_proxy"] = Proxy,
        ["NO_PROXY"] = "localhost,127.0.0.1", ["no_proxy"] = "localhost,127.0.0.1", ["NODE_USE_ENV_PROXY"] = "1",
        ["PYTHONNOUSERSITE"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1",
    };

    /// <summary>A container with the shape W2 gives a person's own workspace, made by hand and started.</summary>
    private async Task<string> StartAsync(IList<string> binds = null)
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        var imagePath = image.Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal));
        var name = $"{_prefix}-image{_containers++}";
        var host = new HostConfig
        {
            NetworkMode = "none",
            Privileged = false,
            ReadonlyRootfs = false,
            CapDrop = ["ALL"],
            CapAdd = ["CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "SETUID", "SETGID", "KILL"],
            SecurityOpt = ["seccomp=" + ProfilePath],   // no no-new-privileges: sudo needs it off
            Init = true,
            Tmpfs = new Dictionary<string, string> { ["/tmp"] = "size=" + 512L * 1024 * 1024 },
            Memory = 2048L * 1024 * 1024,
            MemorySwap = 2048L * 1024 * 1024,
            PidsLimit = 1024,
            Mounts = [new Mount { Type = "volume", Source = $"{_prefix}-workspace{_containers}", Target = WorkspacePath, ReadOnly = false }],
            Binds = binds,
        };
        var created = await podman.Docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = name,
            Image = PodmanFixture.Image,
            User = "0:0",
            Hostname = "localhost",
            Cmd = ["tail", "-f", "/dev/null"],
            WorkingDir = WorkspacePath,
            Env = [.. WorkspaceEnvironment.Select(e => e.Key == "PATH" ? imagePath : $"{e.Key}={e.Value}")],
            HostConfig = host,
        });
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        return created.ID;
    }

    private async Task<ExecResult> ExecAsync(string id, string user, string script)
    {
        using var limit = new CancellationTokenSource(ExecLimit);
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = user,
            WorkingDir = WorkspacePath,
            Cmd = ["bash", "--noprofile", "--norc", "-c", script],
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
        /// <summary>Stdout's lines, trimmed, without the empty ones.</summary>
        public string[] Lines => Stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        public string Describe(string what) =>
            new StringBuilder().Append(what).Append(": exit ").Append(Exit)
                .Append("\n--- stdout ---\n").Append(Tail(Stdout)).Append("\n--- stderr ---\n").Append(Tail(Stderr)).ToString();

        private static string Tail(string text) => text.Length <= 4000 ? text : "..." + text[^4000..];
    }
}
