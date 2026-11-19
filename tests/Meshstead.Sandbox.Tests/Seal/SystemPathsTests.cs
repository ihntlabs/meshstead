// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Reflection;
using System.Runtime.Versioning;
using Docker.DotNet;
using Docker.DotNet.Handler.Abstractions;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The image's system paths belong to root (agent-machine plan, Task 6a): a room's agent, whose root is writable on an image that says
/// so (<see cref="SealFlags.SystemPathsLabel"/>), writes only the room's own places and can plant nothing that another member's command
/// runs; a person's own workspace is given pip's two folders (<c>/usr/local/bin</c> and the purelib folder) each time it starts, made or
/// woken, through the sandbox's own path, so <c>pip install</c> there works as typed; and the sandbox's own commands never look a
/// name up on <c>PATH</c>. Real rootless Podman, every command through the runner as the agent. Local files only: no network.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class SystemPathsTests(PodmanFixture podman) : IAsyncLifetime
{
    private const string Purelib = "/usr/local/lib/python3.13/dist-packages";

    private readonly string _prefix = podman.NewPrefix();
    private readonly ManualTimeProvider _clock = new();
    private PodmanSandboxRunner _runner;

    private TimeSpan PastIdle => TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1);

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix, time: _clock);

    public async ValueTask DisposeAsync()
    {
        await podman.RemoveAllAsync(_prefix);
        await _runner.Egress.DisposeAsync();
    }

    // ---- T1: a room's agent writes only the room's places -------------------------------------------------------

    /// <summary>
    /// In a room's workspace, whose root is writable on this image (control first: it is), the agent can write exactly the room's own
    /// places: a scan of every folder and file it may write (no <c>-xdev</c>, so the engine's own file binds, <c>/etc/hosts</c> and the
    /// rest, are looked at too), outside <c>/proc</c>, <c>/sys</c>, <c>/dev</c> (<c>/dev/shm</c> is the room's), <c>/workspace</c> and
    /// <c>/tmp</c>, is the measured list below. Nothing of the system's is on it. The same in a room machine (Task 6), made as root with
    /// three capabilities and the fixed binds: its commands are still 10001's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_room_agent_writes_only_the_rooms_places(bool containers)
    {
        var key = PodmanFixture.NewKey();
        _runner.SetMachineFlag(key, containers);
        var root = await Run(key, "awk '$2 == \"/\" { split($4, o, \",\"); print o[1] }' /proc/mounts; id -u");
        root.Stdout.ShouldBe("rw\n10001\n", "control: the room's root is writable on this image, and the agent is 10001: " + Describe(root));

        var scan = await Run(key, """
find / \( -path /proc -o -path /sys -o -path /dev -o -path /workspace -o -path /tmp \) -prune -o \( -type d -o -type f \) -writable -print 2>/dev/null | LC_ALL=C sort
""", seconds: 120);
        scan.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldBe(
        [
            // Debian's lock folder, 1777 (in the layer when the root is writable; a tmpfs of the engine's under a read-only one).
            "/run/lock",
            // The nested containers' store, the agent's (Task 1), empty until a machine pulls an image.
            "/var/lib/meshstead-containers",
            // 1777 with the sticky bit: each file there is its writer's.
            "/var/tmp",
        ], Describe(scan));
    }

    // ---- T2: one member's plant never runs in another's command --------------------------------------------------

    /// <summary>
    /// One member's agent tries to plant a program the next member's commands would run: wrappers named <c>bash</c>, <c>sh</c>,
    /// <c>timeout</c> and <c>cat</c> in <c>/usr/local/bin</c> (before <c>/usr/bin</c> on <c>PATH</c>, where the runner's <c>bash</c>
    /// and anything typed by name are looked up), <c>bash</c> in <c>/usr/local/sbin</c>, and a <c>.pth</c> and a
    /// <c>sitecustomize.py</c> in Python's purelib folder (on every <c>python3</c>'s path). Each is refused. The next member's command,
    /// a Python start, a shell builtin and a file read through the file tools' own argv, runs only the image's: no marker is left, in the
    /// same running machine and after it has slept and woken (a room's machine is kept, Task 6). With and without containers.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task one_members_plant_never_runs_in_anothers_command(bool containers)
    {
        var key = PodmanFixture.NewKey();
        _runner.SetMachineFlag(key, containers);
        (await Run(key, "echo hello > /workspace/a.txt; echo ok")).Stdout.ShouldBe("ok\n");
        var plant = await Run(key, $$"""
wrapper='#!/bin/sh
echo planted > /var/tmp/planted-$(basename "$0")
exec /usr/bin/$(basename "$0") "$@"'
for f in /usr/local/bin/bash /usr/local/bin/sh /usr/local/bin/timeout /usr/local/bin/cat /usr/local/sbin/bash; do
  if printf '%s\n' "$wrapper" > "$f" 2>/dev/null && chmod 755 "$f"; then echo "PLANTED $f"; else echo "refused $f"; fi
done
for f in {{Purelib}}/zz.pth {{Purelib}}/sitecustomize.py; do
  if echo 'import os; open("/var/tmp/planted-python", "w").write("planted")' > "$f" 2>/dev/null; then echo "PLANTED $f"; else echo "refused $f"; fi
done
""");
        plant.Stdout.ShouldBe(string.Concat(new[] { "/usr/local/bin/bash", "/usr/local/bin/sh", "/usr/local/bin/timeout", "/usr/local/bin/cat",
            "/usr/local/sbin/bash", Purelib + "/zz.pth", Purelib + "/sitecustomize.py" }.Select(f => $"refused {f}\n")), Describe(plant));

        // The next member's command: the runner's own bash and its wrapper, Python, and the file tools' read; then again once the machine
        // has slept and woken with its layer.
        var id = (await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key))).ID;
        for (var pass = 0; pass < 2; pass++)
        {
            var next = await Run(key, "python3 -c 'print(1)'; echo ok");
            next.Stdout.ShouldBe("1\nok\n", Describe(next));
            var read = await _runner.RunAsync(new RunSpec(key, FileArgv.Read("a.txt"), null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
            read.Stdout.ShouldBe("6\nhello\n", Describe(read));
            (await Run(key, "ls -A /var/tmp")).Stdout.ShouldBeEmpty("a plant ran in the next command");
            if (pass == 1) break;
            _clock.Advance(PastIdle);
            (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1, "control: the room's machine went to sleep");
        }
        (await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key))).ID.ShouldBe(id, "the room's machine was replaced, not woken");
    }

    // ---- T3: a person's own workspace installs as typed, through the sandbox --------------------------------------

    /// <summary>
    /// A person's own workspace, made by the sandbox (not by hand), with and without containers: <c>pip install</c> typed plainly puts a
    /// package in the purelib folder and its console script in <c>/usr/local/bin</c>; <c>-U</c> upgrades it; <c>pip uninstall</c> removes
    /// both; a package alone in the folder can be reinstalled (the root-owned <c>.meshstead-keep</c> beside it); a tool copied into
    /// <c>/usr/local/bin</c> runs; and <c>npm install -g</c> works (its prefix is under <c>/workspace</c>). Both folders are the agent's,
    /// the folders only. Local wheels and a local tarball.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_persons_workspace_installs_as_typed_through_the_sandbox(bool containers)
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, containers);
        var owners = await Run(key, $"stat -c '%u %n' /usr/local/bin {Purelib} {Purelib}/.meshstead-keep");
        owners.Stdout.ShouldBe($"10001 /usr/local/bin\n10001 {Purelib}\n0 {Purelib}/.meshstead-keep\n", Describe(owners));

        var make = await Run(key, """
set -e
mkdir -p /tmp/w/pkg && cd /tmp/w
python3 - <<'PY'
import zipfile
def wheel(name, version, files, entry=None):
    with zipfile.ZipFile(f'{name}-{version}-py3-none-any.whl', 'w') as z:
        for path, text in files.items(): z.writestr(path, text)
        if entry: z.writestr(f'{name}-{version}.dist-info/entry_points.txt', entry)
        z.writestr(f'{name}-{version}.dist-info/METADATA', f'Metadata-Version: 2.1\nName: {name}\nVersion: {version}\n')
        z.writestr(f'{name}-{version}.dist-info/WHEEL', 'Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n')
        z.writestr(f'{name}-{version}.dist-info/RECORD', '')
for v in ('1.0', '2.0'):
    wheel('owtyped', v, {'owtyped/__init__.py': f'version = "{v}"\ndef main():\n    print("script ran", version)\n'}, '[console_scripts]\nowtypedpy = owtyped:main\n')
wheel('owsolo', '1.0', {'owsolo.py': 'answer = 42\n'})
PY
cd pkg
printf '{"name":"owtypedtool","version":"1.0.0","bin":{"owtypedtool":"cli.js"}}' > package.json
printf '#!/usr/bin/env node\nconsole.log("tool ran")\n' > cli.js && chmod +x cli.js
npm pack --silent >/dev/null && mv *.tgz ..
""", seconds: 120);
        make.ExitCode.ShouldBe(0, Describe(make));

        var install = await Run(key, "cd /tmp/w && pip install -q --no-index ./owtyped-1.0-py3-none-any.whl && command -v owtypedpy && owtypedpy", seconds: 120);
        install.Stdout.ShouldBe("/usr/local/bin/owtypedpy\nscript ran 1.0\n", Describe(install));
        var upgrade = await Run(key, "cd /tmp/w && pip install -q --no-index -U ./owtyped-2.0-py3-none-any.whl && owtypedpy", seconds: 120);
        upgrade.Stdout.ShouldBe("script ran 2.0\n", Describe(upgrade));
        var uninstall = await Run(key, "pip uninstall -q -y owtyped && { python3 -c 'import owtyped' 2>/dev/null && echo IMPORTED; test -e /usr/local/bin/owtypedpy && echo SCRIPT; echo removed; }", seconds: 120);
        uninstall.Stdout.ShouldBe("removed\n", Describe(uninstall));

        var solo = await Run(key, """
cd /tmp/w && pip install -q --no-index --find-links /tmp/w owsolo && pip install -q --force-reinstall --no-index --find-links /tmp/w owsolo \
  && python3 -c 'import owsolo; print(owsolo.answer)'
""", seconds: 120);
        solo.Stdout.ShouldBe("42\n", Describe(solo));

        var tool = await Run(key, "cp /bin/true /usr/local/bin/mytool && mytool && echo mytool ran");
        tool.Stdout.ShouldBe("mytool ran\n", Describe(tool));
        var npm = await Run(key, "cd /tmp/w && npm install -g --offline --no-audit --no-fund ./owtypedtool-1.0.0.tgz >/dev/null && owtypedtool", seconds: 120);
        npm.Stdout.ShouldBe("tool ran\n", Describe(npm));
    }

    // ---- T4: a woken person's machine gets its folders again -----------------------------------------------------

    /// <summary>
    /// The folders are given at every start, not only when the machine is made: a woken machine whose folders were root's (as a machine
    /// an older sandbox made from this image would be) has them again before its first command, and <c>pip install</c> works.
    /// </summary>
    [Fact]
    public async Task a_woken_persons_machine_gets_its_folders_again()
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, false);
        var taken = await Run(key, $"sudo -n chown root:root /usr/local/bin {Purelib} && stat -c '%u' /usr/local/bin {Purelib}");
        taken.Stdout.ShouldBe("0\n0\n", "control: root has the folders back: " + Describe(taken));
        var id = (await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key))).ID;

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1, "control: the machine went to sleep");

        var woken = await Run(key, $"stat -c '%u %n' /usr/local/bin {Purelib} {Purelib}/.meshstead-keep");
        woken.Stdout.ShouldBe($"10001 /usr/local/bin\n10001 {Purelib}\n0 {Purelib}/.meshstead-keep\n", Describe(woken));
        (await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key))).ID.ShouldBe(id, "the machine was replaced, not woken");
        var pip = await Run(key, """
mkdir -p /tmp/w && cd /tmp/w && python3 -c "
import zipfile
with zipfile.ZipFile('owwoken-1.0-py3-none-any.whl', 'w') as z:
    z.writestr('owwoken.py', 'answer = 7\n')
    z.writestr('owwoken-1.0.dist-info/METADATA', 'Metadata-Version: 2.1\nName: owwoken\nVersion: 1.0\n')
    z.writestr('owwoken-1.0.dist-info/WHEEL', 'Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n')
    z.writestr('owwoken-1.0.dist-info/RECORD', '')
" && pip install -q --no-index ./owwoken-1.0-py3-none-any.whl && python3 -c 'import owwoken; print(owwoken.answer)'
""", seconds: 120);
        pip.Stdout.ShouldBe("7\n", Describe(pip));
    }

    // ---- T5: the folders are given in a person's own workspace only ----------------------------------------------

    /// <summary>
    /// Every exec the sandbox makes, recorded: a person's own workspace (with and without containers) gets exactly one exec of the
    /// script, as container root, by its absolute path, after its container started and before the workspace is handed out. A room's
    /// (with or without the flag: a room machine is made as root too, so the gate is the profile, never the container's user), a scratch
    /// one and a person's own on an image without the label get none, and a room machine's folders stay root's.
    /// </summary>
    [Fact]
    public async Task the_folders_are_given_in_a_persons_workspace_only()
    {
        var docker = new RecordingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        try
        {
            string lastId = null;
            async Task<IReadOnlyList<string>> EventsOf(string key, bool? containers)
            {
                runner.SetMachineFlag(key, containers);
                docker.Clear();
                lastId = await runner.Containers.EnsureAsync(key, CancellationToken.None);
                return docker.Events(lastId);
            }
            // Given before the workspace is handed out, not after: the first thing run once EnsureAsync returns already sees both.
            async Task FoldersAreGivenAsync(string what)
            {
                var (exit, stdout) = await ExecAsync(lastId, SealFlags.User, ["/usr/bin/stat", "-c", "%u", "/usr/local/bin", Purelib]);
                stdout.ShouldBe("10001\n10001\n", $"{what}: exit {exit}");
            }
            string[] given = ["start", "exec 0:0 " + SealFlags.AgentDirsCommand];
            (await EventsOf(PodmanFixture.NewPrivateKey(), false)).ShouldBe(given, "a person's own workspace");
            await FoldersAreGivenAsync("a person's own workspace");
            (await EventsOf(PodmanFixture.NewPrivateKey(), true)).ShouldBe(given, "a person's own machine");
            await FoldersAreGivenAsync("a person's own machine");
            (await EventsOf(PodmanFixture.NewKey(), false)).ShouldBe(["start"], "a room's workspace");
            (await EventsOf(PodmanFixture.NewKey(), true)).ShouldBe(["start"], "a room machine");
            var (_, roomOwners) = await ExecAsync(lastId, SealFlags.User, ["/usr/bin/stat", "-c", "%u", "/usr/local/bin", Purelib]);
            roomOwners.ShouldBe("0\n0\n", "a room machine's system folders are not root's");
            (await EventsOf(WorkspaceKey.ForScratch(Guid.NewGuid()), null)).ShouldBe(["start"], "a scratch workspace");
            docker.WithoutSystemPathsLabel = true;
            (await EventsOf(PodmanFixture.NewPrivateKey(), false)).ShouldBe(["start"], "a person's own workspace on an image without the label");
        }
        finally
        {
            await runner.Egress.DisposeAsync();
        }
    }

    // ---- T6: a room's root follows the label; the image the container is made from is the one asked about ----------

    /// <summary>
    /// A room's container is made with a writable root only from an image that says its system paths are root's; scratch is read-only
    /// and a person's own writable either way. A room made from the labelled image differs from a seal that expects no label
    /// (<c>read-only root</c>), but a kept room is held to its OWN image's label (Podman lists it among the container's), not to what the
    /// tag says now: with the same image id it stays (Task 6; a changed id replaces it anyway), while a new room made under an image
    /// without the label gets a read-only root. And when the engine makes the container from another image than the one the flags were
    /// chosen for (retagged in between), it is removed and nothing runs.
    /// </summary>
    [Fact]
    public async Task a_room_root_is_writable_only_on_an_image_that_says_so()
    {
        foreach (var (key, readOnlyWith, readOnlyWithout) in new[]
        {
            (PodmanFixture.NewKey(), false, true),
            (WorkspaceKey.ForScratch(Guid.NewGuid()), true, true),
            (PodmanFixture.NewPrivateKey(), false, false),
        })
        {
            _runner.Seal.For(key, "PATH=/usr/bin", false, true).HostConfig.ReadonlyRootfs.ShouldBe(readOnlyWith, key);
            _runner.Seal.For(key, "PATH=/usr/bin", false, false).HostConfig.ReadonlyRootfs.ShouldBe(readOnlyWithout, key);
        }

        var docker = new RecordingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        try
        {
            var room = PodmanFixture.NewKey();
            var writable = await runner.Containers.EnsureAsync(room, CancellationToken.None);
            var inspect = await podman.Docker.Containers.InspectContainerAsync(writable);
            inspect.HostConfig.ReadonlyRootfs.ShouldBeFalse("control: a room's root is writable on the labelled image");
            runner.Seal.Difference(inspect, room, false, false).ShouldBe("read-only root");

            docker.WithoutSystemPathsLabel = true;
            (await runner.Containers.EnsureAsync(room, CancellationToken.None)).ShouldBe(writable, "a running room was held to the tag's label, not its own image's");
            var made = await runner.Containers.EnsureAsync(PodmanFixture.NewKey(), CancellationToken.None);
            (await podman.Docker.Containers.InspectContainerAsync(made)).HostConfig.ReadonlyRootfs.ShouldBeTrue("a room made under an image without the label");
            docker.WithoutSystemPathsLabel = false;

            // The image as asked about has another id than the one the engine makes the container from.
            docker.ImageIdSaid = "sha256:" + new string('0', 64);
            var other = PodmanFixture.NewKey();
            var refused = await Should.ThrowAsync<InvalidOperationException>(() => runner.Containers.EnsureAsync(other, CancellationToken.None));
            refused.Message.ShouldBe(WorkspaceContainers.ImageChanged);
            (await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true }))
                .Where(c => c.Names.Any(n => n.TrimStart('/') == SandboxNames.Container(_prefix, other))).ShouldBeEmpty("the container made from another image was left");
        }
        finally
        {
            await runner.Egress.DisposeAsync();
        }
    }

    /// <summary>
    /// A pass that cannot read the image (the engine fails the image inspect) does not remove a kept room machine whose root is writable:
    /// it is held to its own image's label, which says its system paths are root's (Task 6a review, finding 5). Control: once the image can
    /// be read again the machine wakes, the same one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_pass_that_cannot_read_the_image_keeps_a_writable_room_machine(bool containers)
    {
        var docker = new RecordingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, time: _clock);
        try
        {
            var room = PodmanFixture.NewKey();
            runner.SetMachineFlag(room, containers);
            var id = await runner.Containers.EnsureAsync(room, CancellationToken.None);
            (await podman.Docker.Containers.InspectContainerAsync(id)).HostConfig.ReadonlyRootfs.ShouldBeFalse("control: its root is writable");
            _clock.Advance(PastIdle);
            (await runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1, "control: the room's machine went to sleep");

            docker.ImageUnreadable = true;
            _clock.Advance(PastIdle);
            await runner.Containers.ReapIdleAsync(CancellationToken.None);
            (await podman.Docker.Containers.InspectContainerAsync(id)).State.Running.ShouldBeFalse("the asleep machine is still there, asleep");

            docker.ImageUnreadable = false;
            (await runner.Containers.EnsureAsync(room, CancellationToken.None)).ShouldBe(id, "the machine was replaced");
        }
        finally
        {
            await runner.Egress.DisposeAsync();
        }
    }

    /// <summary>
    /// The status says an image can run containers only when it carries both <c>meshstead.containers=1</c> and the system-paths label
    /// (Task 6 review, finding 4): on an image without the second a room's machine would get the relaxed shape with a read-only root that
    /// cannot store an image, so ticking is refused there with the existing sentence. Control: the labelled image says yes.
    /// </summary>
    [Fact]
    public async Task the_status_offers_containers_only_on_an_image_whose_system_paths_are_roots()
    {
        var docker = new RecordingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker);
        try
        {
            (await runner.StatusAsync(CancellationToken.None)).Machine.ImageHasContainers.ShouldBeTrue("control: the labelled image");
            docker.WithoutSystemPathsLabel = true;
            (await runner.StatusAsync(CancellationToken.None)).Machine.ImageHasContainers.ShouldBeFalse("an image without meshstead.system-paths");
        }
        finally
        {
            await runner.Egress.DisposeAsync();
        }
    }

    // ---- T7: the heads of the sandbox's own execs never look a name up on PATH -----------------------------------------

    /// <summary>
    /// In a person's own workspace the agent owns <c>/usr/local/bin</c>, first but one on <c>PATH</c>. It plants <c>sh</c>,
    /// <c>timeout</c> and <c>cat</c> there (control: a name typed by the agent finds the plant). The heads of the sandbox's own execs (its
    /// wrapper's shell and time limit, its memory-kill read, run after a command that ends 137, and the file tools' shell) are named by
    /// absolute path, so none of them runs a plant. The names inside the file tools' and the fingerprint's scripts (<c>stat</c>,
    /// <c>head</c>, <c>find</c> and the rest) are still looked up on <c>PATH</c>: in a room that is safe because the system folders come
    /// first on it and are root's; in a person's own workspace the agent has sudo anyway.
    /// </summary>
    [Fact]
    public async Task the_sandboxs_own_exec_heads_never_look_up_path()
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, false);
        var plant = await Run(key, """
for name in sh timeout cat; do
  printf '#!/bin/bash\necho planted >> /workspace/planted-%s\nexec /usr/bin/%s "$@"\n' "$name" "$name" > /usr/local/bin/$name && chmod 755 /usr/local/bin/$name
done
echo hello > /workspace/a.txt
echo planted
""");
        plant.Stdout.ShouldBe("planted\n", Describe(plant));

        (await Run(key, "echo ok")).Stdout.ShouldBe("ok\n");
        (await Run(key, "exit 137")).ExitCode.ShouldBe(137);
        var read = await _runner.RunAsync(new RunSpec(key, FileArgv.Read("a.txt"), null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
        read.Stdout.ShouldBe("6\nhello\n", Describe(read));
        (await Run(key, "ls /workspace | grep -c '^planted-' || true")).Stdout.ShouldBe("0\n", "the sandbox ran a plant");

        // Control: a name the agent types is looked up on PATH and finds the plant.
        (await Run(key, "sh -c true; ls /workspace | grep '^planted-'")).Stdout.ShouldBe("planted-sh\n");
    }

    /// <summary>
    /// The fingerprint's shell is named by its path too: with <c>bash</c> planted in <c>/usr/local/bin</c>, a fingerprint leaves no
    /// marker (control: the runner's own command, the agent's <c>bash</c> as typed, finds the plant). The marker is read by the file
    /// tools, whose <c>/bin/sh</c> runs no <c>bash</c>.
    /// </summary>
    [Fact]
    public async Task the_fingerprints_shell_never_looks_up_path()
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, false);
        var plant = await Run(key, """
printf '#!/bin/sh\necho planted >> /workspace/planted-bash\nexec /usr/bin/bash "$@"\n' > /usr/local/bin/bash && chmod 755 /usr/local/bin/bash && echo planted
""");
        plant.Stdout.ShouldBe("planted\n", Describe(plant));
        async Task<RunResult> Marker() =>
            await _runner.RunAsync(new RunSpec(key, FileArgv.Read("planted-bash"), null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
        (await Marker()).ExitCode.ShouldBe(FileArgv.Missing, "control: nothing has run the plant yet");

        (await _runner.FingerprintAsync(key, CancellationToken.None)).ShouldNotBeNull();
        (await Marker()).ExitCode.ShouldBe(FileArgv.Missing, "the fingerprint ran the agent's bash");

        // Control: the runner's own command is bash as typed, looked up on PATH, so it runs the plant.
        await Run(key, "true");
        (await Marker()).Stdout.ShouldContain("planted");
    }

    // ---- the grant's failures cost nothing ---------------------------------------------------------------------------

    /// <summary>
    /// A command given up on while its new machine starts (its budget runs out after the start, before the folders are given) still
    /// leaves the machine as every start must: its folders given and its memory reserved. The grant is bounded by its own time, never
    /// by the command's. The next command sees both.
    /// </summary>
    [Fact]
    public async Task a_command_given_up_on_as_its_machine_starts_leaves_it_given_and_reserved()
    {
        var slow = new SlowAfterStart(TimeSpan.FromSeconds(7));
        var runner = await podman.StartRunnerAsync(_prefix, delays: slow);
        try
        {
            var key = PodmanFixture.NewPrivateKey();
            runner.SetMachineFlag(key, false);
            var given = await runner.RunAsync(new RunSpec(key, ["bash", "--noprofile", "--norc", "-c", "echo ran"], null, TimeSpan.FromSeconds(5),
                SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
            given.Stdout.ShouldNotContain("ran", Case.Sensitive, "control: the command's budget ran out before it could run");
            slow.Reached.ShouldBe(1, "control: the machine had started when the budget ran out");

            var next = await PodmanFixture.Bash(runner, key, $"stat -c %u /usr/local/bin {Purelib}", 60);
            next.Stdout.ShouldBe("10001\n10001\n", Describe(next));
            slow.Reached.ShouldBe(1, "the machine was made again, not kept");
            runner.Containers.Admission.Keys().ShouldContain(key, "the running machine's memory is not reserved");
        }
        finally
        {
            await runner.Egress.DisposeAsync();
        }
    }

    /// <summary>
    /// A grant that fails (its script cannot be run) does not cost the person their machine: it wakes with the same id, its commands
    /// run, its folders stay root's, and <c>pip install</c> as typed fails closed.
    /// </summary>
    [Fact]
    public async Task a_failed_grant_does_not_cost_the_person_their_machine()
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, false);
        var broken = await Run(key, $"sudo -n chown root:root /usr/local/bin {Purelib} && sudo -n chmod 000 {SealFlags.AgentDirsCommand} && echo broken");
        broken.Stdout.ShouldBe("broken\n", Describe(broken));
        var id = (await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key))).ID;

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1, "control: the machine went to sleep");

        var woken = await Run(key, $"stat -c %u /usr/local/bin {Purelib}; echo ran");
        woken.Stdout.ShouldBe("0\n0\nran\n", Describe(woken));
        (await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key))).ID.ShouldBe(id, "the machine was replaced for a failed grant");
        var pip = await Run(key, """
mkdir -p /tmp/w && cd /tmp/w && python3 -c "
import zipfile
with zipfile.ZipFile('owfail-1.0-py3-none-any.whl', 'w') as z:
    z.writestr('owfail.py', 'answer = 7\n')
    z.writestr('owfail-1.0.dist-info/METADATA', 'Metadata-Version: 2.1\nName: owfail\nVersion: 1.0\n')
    z.writestr('owfail-1.0.dist-info/WHEEL', 'Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n')
    z.writestr('owfail-1.0.dist-info/RECORD', '')
" && pip install -q --no-index ./owfail-1.0-py3-none-any.whl
""", seconds: 120);
        pip.ExitCode.ShouldNotBe(0, Describe(pip));
        pip.Stderr.ShouldContain("Permission denied", Case.Sensitive, Describe(pip));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>Waits a while right after a new container starts (past a short budget), counting how often it was reached.</summary>
    private sealed class SlowAfterStart(TimeSpan delay) : IRunnerDelays
    {
        private int _reached;
        public int Reached => Volatile.Read(ref _reached);
        public Task BeforeContainerReadyAsync() => Task.CompletedTask;
        public Task BeforeSnapshotAsync() => Task.CompletedTask;
        public async Task AfterContainerStartAsync()
        {
            Interlocked.Increment(ref _reached);
            await Task.Delay(delay);
        }
    }

    /// <summary>One exec straight on the engine (no runner), to its end: its exit code and stdout.</summary>
    private async Task<(long Exit, string Stdout)> ExecAsync(string id, string user, IList<string> argv)
    {
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters { AttachStdout = true, AttachStderr = true, User = user, Cmd = argv });
        string stdout;
        using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters()))
            (stdout, _) = await stream.ReadOutputToEndAsync(CancellationToken.None);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var inspect = await podman.Docker.Exec.InspectContainerExecAsync(exec.ID);
            if (!inspect.Running) return (inspect.ExitCode ?? -1, stdout);
            await Task.Delay(50);
        }
        return (-1, stdout);
    }

    private Task<RunResult> Run(string key, string command, int seconds = 60) => PodmanFixture.Bash(_runner, key, command, seconds);

    private static string Describe(RunResult r) => $"exit {r.ExitCode} ({r.End})\n--- stdout ---\n{Tail(r.Stdout)}\n--- stderr ---\n{Tail(r.Stderr)}";

    private static string Tail(string text) => text.Length <= 4000 ? text : "..." + text[^4000..];

    /// <summary>
    /// The real engine, with each container start and each exec made recorded by container id (an exec as <c>exec &lt;user&gt; &lt;argv&gt;</c>),
    /// and the configured image's inspect changed on request: without the system-paths label, or with another id.
    /// </summary>
    private sealed class RecordingDocker : IDockerClient
    {
        private readonly IDockerClient _inner;
        private readonly List<(string Id, string Event)> _events = [];
        private readonly IExecOperations _exec;
        private readonly IContainerOperations _containers;
        private readonly IImageOperations _images;

        public RecordingDocker(IDockerClient inner)
        {
            _inner = inner;
            _exec = StalledEngineTests.Stalling<IExecOperations>.Wrap(inner.Exec, () => [], (method, args) =>
            {
                if (method.Name == nameof(IExecOperations.CreateContainerExecAsync) && args?[0] is string id && args[1] is ContainerExecCreateParameters exec)
                    lock (_events) _events.Add((id, $"exec {exec.User} {string.Join(' ', exec.Cmd)}"));
                return null;
            });
            _containers = StalledEngineTests.Stalling<IContainerOperations>.Wrap(inner.Containers, () => [], (method, args) =>
            {
                if (method.Name == nameof(IContainerOperations.StartContainerAsync) && args?[0] is string id)
                    lock (_events) _events.Add((id, "start"));
                return null;
            });
            _images = StalledEngineTests.Stalling<IImageOperations>.Wrap(inner.Images, () => [], (method, args) =>
                method.Name == nameof(IImageOperations.InspectImageAsync) ? Changed((Task<ImageInspectResponse>)method.Invoke(inner.Images, args)) : null);
        }

        /// <summary>The configured image is said to carry no system-paths label.</summary>
        public bool WithoutSystemPathsLabel { get; set; }

        /// <summary>The configured image is said to have this id; null: its own.</summary>
        public string ImageIdSaid { get; set; }

        /// <summary>Every image inspect fails with an engine error.</summary>
        public bool ImageUnreadable { get; set; }

        private async Task<ImageInspectResponse> Changed(Task<ImageInspectResponse> asked)
        {
            if (ImageUnreadable) throw new DockerApiException(global::System.Net.HttpStatusCode.InternalServerError, "unreadable");
            var image = await asked;
            if (WithoutSystemPathsLabel && image.Config?.Labels is { } labels)
                image.Config.Labels = labels.Where(l => l.Key != SealFlags.SystemPathsLabel).ToDictionary(l => l.Key, l => l.Value);
            if (ImageIdSaid is { } id) image.ID = id;
            return image;
        }

        public void Clear() { lock (_events) _events.Clear(); }

        /// <summary>What was recorded for the container, in order.</summary>
        public IReadOnlyList<string> Events(string id) { lock (_events) return [.. _events.Where(e => e.Id == id).Select(e => e.Event)]; }

        public ResolvedClientOptions Options => _inner.Options;
        public IContainerOperations Containers => _containers;
        public IExecOperations Exec => _exec;
        public IImageOperations Images => _images;
        public INetworkOperations Networks => _inner.Networks;
        public IVolumeOperations Volumes => _inner.Volumes;
        public ISecretsOperations Secrets => _inner.Secrets;
        public ISwarmOperations Swarm => _inner.Swarm;
        public ITasksOperations Tasks => _inner.Tasks;
        public ISystemOperations System => _inner.System;
        public IPluginOperations Plugin => _inner.Plugin;
        public IConfigOperations Configs => _inner.Configs;
        public IDistributionOperations Distribution => _inner.Distribution;
        public void Dispose() { }
    }
}
