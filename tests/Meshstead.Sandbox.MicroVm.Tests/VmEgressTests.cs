using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.GuestAgent;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// A microVM's network (the plan's T9 rows 1-8) on real microVMs, through the host's own pieces (<see cref="VmRig.KvmAsync"/>: the
/// runner, the workspace machines, the egress sockets over <see cref="VmEgressPlacement"/>) and a stand-in for the core
/// (<see cref="StubCore"/>), which reads every preamble the service sends. A guest's request goes from its proxy settings to the
/// forwarder on 127.0.0.1:3128, over vsock to its machine's <c>sock/v_3128</c>, and from there to the core with the socket's key.
/// Run as the KVM test account (<c>remote-test-vm.sh</c>); without KVM each row skips with the doctor's sentence, or fails under
/// <c>MESHSTEAD_REQUIRE_KVM=1</c>.
/// </summary>
[Collection("kvm")]
public sealed class VmEgressTests(KvmFixture kvm, ITestOutputHelper output)
{
    /// <summary>A plain-http request through the guest's forwarder, its body then its status on a line of its own.</summary>
    private const string Curl = "curl -s -S --max-time 30 -x http://127.0.0.1:3128 -w '\\nstatus %{http_code}\\n'";

    private const string NetworkSkip =
        "Behind the network switch: the core's stand-in dials the real hosts. Set MESHSTEAD_TEST_NETWORK=1 on a test host with network.";

    private void Fact(string text)
    {
        output.WriteLine(text);
        kvm.Record(text);
    }

    /// <summary>Row 1: a request reaches the core with its machine's key, whatever the request names (here: another key, as its host).</summary>
    [Fact]
    public async Task a_proxied_request_reaches_the_core_with_the_machines_key()
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Person);
        var other = VmRig.NewKey(MachineKind.Room);

        var run = await rig.RunAsync(key, $"{Curl} http://{other}/");

        Fact($"row1: {run.Stdout.Replace('\n', '|')} {run.Stderr.Replace('\n', '|')}");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe($"reached {other}\nstatus 200\n", "the request did not reach the core through the machine's socket");
        core.Preambles.Select(p => (p.Key, p.Host)).ToList().ShouldBe([(key, other)], "the core was asked under another key than the machine's own");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 2: two machines, a person's and a room's, each reach the core under its own key only; and a guest reaches no host port but
    /// its own 3128 (cloud-hypervisor joins the guest's port to its own folder's socket, so no name of another machine's exists for it).
    /// </summary>
    [Fact]
    public async Task one_machine_cannot_use_anothers_socket()
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var a = VmRig.NewKey(MachineKind.Person);
        var b = VmRig.NewKey(MachineKind.Room);

        var fromA = await rig.RunAsync(a, $"{Curl} http://a.test/");
        var fromB = await rig.RunAsync(b, $"{Curl} http://b.test/");
        var ports = await rig.RunAsync(a,
            "for p in 600 3127 3129 8080; do printf 'x' | /usr/bin/socat -t 2 - VSOCK-CONNECT:2:$p > /dev/null 2>&1 && echo \"open $p\" || echo \"closed $p\"; done");

        Fact($"row2: a {fromA.Stdout.Replace('\n', '|')} b {fromB.Stdout.Replace('\n', '|')} ports {ports.Stdout.Replace('\n', '|')}");
        fromA.Stdout.ShouldBe("reached a.test\nstatus 200\n", fromA.Stderr);
        fromB.Stdout.ShouldBe("reached b.test\nstatus 200\n", fromB.Stderr);
        core.Preambles.Select(p => (p.Host, p.Key)).Order().ToList().ShouldBe([("a.test", a), ("b.test", b)],
            "a machine reached the core under another machine's key");
        ports.Stdout.ShouldBe("closed 600\nclosed 3127\nclosed 3129\nclosed 8080\n", "a guest reached a host port other than its own 3128");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 3: a sleep closes the machine's socket (and its <c>sock/</c>) and keeps its disks: the workspace's file is there at the wake.</summary>
    [Fact]
    public async Task sleep_closes_the_socket_and_keeps_workspace_img()
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => { s.EgressCore = core.Address; s.IdleSeconds = 0; });
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);

        (await rig.RunAsync(key, "echo kept > /workspace/t9-marker && sync")).ExitCode.ShouldBe(0);
        File.Exists(rig.Egress.SocketPath(key)).ShouldBeTrue("control: the running machine has its socket");
        var image = new FileInfo(folders.WorkspaceImage).Length;

        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");

        Path.Exists(folders.EgressSocket).ShouldBeFalse("the sleeping machine's socket was not closed");
        Directory.Exists(folders.Sock).ShouldBeFalse("the sleeping machine's sock/ was not closed with its socket");
        File.Exists(folders.WorkspaceImage).ShouldBeTrue("the sleep deleted workspace.img");
        new FileInfo(folders.WorkspaceImage).Length.ShouldBe(image);
        File.Exists(folders.LayerImage).ShouldBeTrue("the sleep deleted layer.img");
        File.Exists(folders.KeyFile).ShouldBeTrue("the sleep deleted the machine's host folder");

        var after = await rig.RunAsync(key, "cat /workspace/t9-marker");
        Fact($"row3: after the wake '{after.Stdout.Trim()}'");
        after.Stdout.ShouldBe("kept\n", "the workspace's file did not survive the sleep");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 4: a host the core refuses is a 403 in the guest, with the refusal's sentence as its body.</summary>
    [Fact]
    public async Task a_refused_host_is_a_403_with_the_sentence()
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Person);

        var run = await rig.RunAsync(key, $"{Curl} http://{StubCore.Refused}/");

        Fact($"row4: {run.Stdout.Replace('\n', '|')}");
        run.Stdout.ShouldBe(EgressWire.Says(EgressRefusal.Local) + "\n\nstatus 403\n", "the refusal did not reach the guest as a 403 with its sentence");
        core.Preambles.Select(p => (p.Key, p.Host)).ToList().ShouldBe([(key, StubCore.Refused)]);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 5: apt (its https sources, by its proxy setting; any fetch that fails is an error), pip and npm (by the proxy variables)
    /// fetch through the forwarder, every connection under the machine's key. The core's stand-in dials the hosts, so this row needs network (MESHSTEAD_TEST_NETWORK=1).
    /// </summary>
    [Fact]
    public async Task apt_pip_and_npm_go_through_the_proxy()
    {
        kvm.RequireOrSkip();
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", NetworkSkip);
        await using var core = new StubCore(dial: true);
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Person);

        var run = await rig.RunAsync(key, """
            sudo apt-get update --error-on=any > /tmp/apt.out 2>&1; echo "apt $?"
            python3 -m pip download --no-deps --disable-pip-version-check -d /tmp/pip six > /tmp/pip.out 2>&1; echo "pip $?"
            npm view is-number version > /tmp/npm.out 2>&1; echo "npm $?"
            tail -n 3 /tmp/apt.out /tmp/pip.out /tmp/npm.out
            """, seconds: 300);

        var hosts = core.Preambles.Select(p => p.Host).Distinct().Order().ToList();
        Fact($"row5: {run.Stdout.Replace('\n', '|')}; hosts {string.Join(',', hosts)}");
        Parse.After(run.Stdout, "apt").ShouldBe("0", run.Stdout);
        Parse.After(run.Stdout, "pip").ShouldBe("0", run.Stdout);
        Parse.After(run.Stdout, "npm").ShouldBe("0", run.Stdout);
        core.Preambles.Select(p => p.Key).Distinct().ToList().ShouldBe([key], "a connection reached the core under another key");
        hosts.ShouldContain("deb.debian.org", "apt did not reach the core");
        hosts.ShouldContain("pypi.org", "pip did not reach the core");
        hosts.ShouldContain("registry.npmjs.org", "npm did not reach the core");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 6: a machine woken from its sleep has a socket again, made for the wake, and its requests reach the core.</summary>
    [Fact]
    public async Task a_woken_machine_has_a_new_socket()
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => { s.EgressCore = core.Address; s.IdleSeconds = 0; });
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);

        (await rig.RunAsync(key, $"{Curl} http://before.test/")).Stdout.ShouldBe("reached before.test\nstatus 200\n", "control: the first boot's network");
        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");
        Path.Exists(folders.EgressSocket).ShouldBeFalse("control: the sleep closed the socket");

        var after = await rig.RunAsync(key, $"{Curl} http://after.test/");

        Fact($"row6: after the wake {after.Stdout.Replace('\n', '|')} {after.Stderr.Replace('\n', '|')}");
        rig.Launcher.Spawns.Count.ShouldBe(2, "control: the second command woke the machine");
        after.Stdout.ShouldBe("reached after.test\nstatus 200\n", "the woken machine's request did not reach the core");
        File.Exists(folders.EgressSocket).ShouldBeTrue("the woken machine has no socket");
        core.Preambles.Select(p => (p.Key, p.Host)).ToList().ShouldBe([(key, "before.test"), (key, "after.test")]);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 7: while root kills the forwarder 20 times, 10001 tries to bind 127.0.0.1:3128 in a loop (with SO_REUSEADDR and
    /// SO_REUSEPORT): every bind fails, and a request after each restart reaches the core. The precondition: each kill left a moment
    /// with no forwarder running (the window a forwarder that binds its own port would open).
    /// </summary>
    [Fact]
    public async Task the_forwarder_restart_leaves_no_port_squat_window()
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => { s.EgressCore = core.Address; s.Cpus = 2; });
        var key = VmRig.NewKey(MachineKind.Person);

        var run = await rig.RunAsync(key, $$"""
            rm -f /tmp/stop /tmp/binds
            python3 -I -c '
            import os, socket
            bound = refused = 0
            while not os.path.exists("/tmp/stop"):
                s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
                s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEPORT, 1)
                try:
                    s.bind(("127.0.0.1", 3128))
                    bound += 1
                except OSError:
                    refused += 1
                s.close()
            open("/tmp/binds", "w").write("binds %d %d\n" % (bound, refused))
            ' &
            binder=$!
            gaps=0
            for i in $(seq 20); do
              old=$(pgrep -u 10002 -o)
              sudo kill -9 "$old"
              gap=0 new=
              for t in $(seq 200); do
                new=$(pgrep -u 10002 -o)
                [ -z "$new" ] && gap=1
                [ -n "$new" ] && [ "$new" != "$old" ] && break
                sleep 0.05
              done
              gaps=$((gaps + gap))
              echo "restart $i $old $new $({{Curl}} http://r7-$i.test/ | tr '\n' ' ')"
            done
            echo "gaps $gaps"
            touch /tmp/stop
            wait "$binder"
            cat /tmp/binds
            """, seconds: 180);

        Fact($"row7: {Parse.After(run.Stdout, "gaps")} gaps; {Parse.After(run.Stdout, "binds")} (bound, refused); last {run.Stdout.Split('\n').LastOrDefault(l => l.StartsWith("restart ", StringComparison.Ordinal))}");
        run.ExitCode.ShouldBe(0, run.Stdout + run.Stderr);
        Parse.After(run.Stdout, "gaps").ShouldBe("20", "the precondition: every kill left a moment with no forwarder");
        var binds = Parse.After(run.Stdout, "binds").Split(' ');
        int.Parse(binds[1], CultureInfo.InvariantCulture).ShouldBeGreaterThan(20, "the precondition: 10001 tried to bind throughout");
        binds[0].ShouldBe("0", "10001 bound the forwarder's port while the forwarder was down");
        for (var i = 1; i <= 20; i++)
        {
            var line = run.Stdout.Split('\n').Single(l => l.StartsWith($"restart {i} ", StringComparison.Ordinal));
            line.ShouldEndWith($"reached r7-{i}.test status 200 ", customMessage: "a request after a restart did not reach the core");
            var pids = line.Split(' ');
            pids[3].ShouldNotBe(pids[2], "control: the forwarder was started again");
        }
        core.Preambles.Count.ShouldBe(20);
        core.Preambles.ShouldAllBe(p => p.Key == key);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 8: the forwarder runs the lower's Python and script, through the lower's loader: a <c>python3</c>, a versioned python, a
    /// <c>meshstead-egress</c>, an <c>egress.py</c> and a standard library module planted in the machine's writable root are never run
    /// by it (each writes a marker when it runs, which the row proves first). The forwarder started after the plants maps only files
    /// of the lower, and the guest's network works through it.
    /// </summary>
    [Fact]
    public async Task the_forwarder_runs_from_the_lower()
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Person);

        var plant = await rig.RunAsync(key, """
            set -eu
            cd /tmp
            v=$(readlink /usr/bin/python3)
            cat > plant.c <<'C'
            #include <fcntl.h>
            #include <string.h>
            #include <unistd.h>
            int main(void) {
              char path[300] = "/tmp/planted-";
              strncat(path, NAME, 200);
              int fd = open(path, O_CREAT | O_WRONLY, 0666);
              if (fd >= 0) close(fd);
              return 1;
            }
            C
            for n in python3 "$v" meshstead-egress; do gcc -static -O1 -DNAME="\"$n\"" -o "/tmp/plant-$n" plant.c; done
            printf '\nopen("/tmp/planted-socket.py", "w").close()\n' | sudo tee -a "/usr/lib/$v/socket.py" > /dev/null
            sudo rm -f /usr/local/libexec/meshstead/egress.py /usr/local/libexec/meshstead/meshstead-egress /usr/bin/python3
            printf 'open("/tmp/planted-egress.py", "w").close()\n' | sudo tee /usr/local/libexec/meshstead/egress.py > /dev/null
            sudo cp /tmp/plant-meshstead-egress /usr/local/libexec/meshstead/meshstead-egress
            sudo cp /tmp/plant-python3 /usr/bin/python3
            # The plants fire when run: each name by its path, and the module from the lower's binary pointed at the merged root.
            PYTHONHOME=/usr "/run/meshstead/ro/usr/bin/$v" -S -c 'import socket' || true
            "/run/meshstead/ro/usr/bin/$v" -I -S /usr/local/libexec/meshstead/egress.py || true
            /usr/bin/python3 || true
            /usr/local/libexec/meshstead/meshstead-egress || true
            # Unlinked first: a forwarder that ran this file would keep it busy for a copy over it.
            sudo rm -f "/usr/bin/$v"
            sudo cp "/tmp/plant-$v" "/usr/bin/$v"
            "/usr/bin/$v" || true
            echo "self-test $(ls /tmp | grep '^planted-' | sort | tr '\n' ' ')"
            rm -f /tmp/planted-*
            echo "version $v"
            """, seconds: 180);
        Fact("row8 plants: " + plant.Stdout.Replace('\n', '|') + plant.Stderr.Replace('\n', '|'));
        plant.ExitCode.ShouldBe(0, plant.Stdout + plant.Stderr);
        var version = Parse.After(plant.Stdout, "version");
        Parse.After(plant.Stdout, "self-test").ShouldBe($"planted-egress.py planted-meshstead-egress planted-python3 planted-{version} planted-socket.py",
            "the precondition: every plant writes its marker when it is run");

        var run = await rig.RunAsync(key, $$"""
            old=$(pgrep -u 10002 -o)
            sudo kill -9 "$old"
            new=
            for t in $(seq 200); do
              new=$(pgrep -u 10002 -o)
              [ -n "$new" ] && [ "$new" != "$old" ] && break
              sleep 0.05
            done
            sleep 3
            now=$(pgrep -u 10002 -o)
            echo "pids $old $new $now"
            echo "cmdline $(sudo cat /proc/$now/cmdline | tr '\0' ' ')"
            sudo awk '$6 ~ /^\// { print "map", $6 }' /proc/$now/maps | sort -u
            echo "markers $(ls /tmp | grep -c '^planted-')"
            echo "reply $({{Curl}} http://r8.test/ | tr '\n' ' ')"
            """, seconds: 120);

        Fact("row8 after: " + run.Stdout.Replace('\n', '|'));
        Parse.After(run.Stdout, "markers").ShouldBe("0", "a planted python, script or module of the merged root was run by the forwarder");
        var pids = Parse.After(run.Stdout, "pids").Split(' ');
        pids.Length.ShouldBe(3, "control: a forwarder ran after the kill");
        pids[2].ShouldBe(pids[1], "the forwarder started after the plants did not keep running");
        Parse.After(run.Stdout, "cmdline").ShouldContain("/run/meshstead/ro/usr/bin/python3 -I -S /run/meshstead/ro/usr/local/libexec/meshstead/egress.py");
        var maps = run.Stdout.Split('\n').Where(l => l.StartsWith("map ", StringComparison.Ordinal)).Select(l => l[4..]).ToList();
        maps.ShouldNotBeEmpty("control: the forwarder's mapped files were read");
        maps.ShouldAllBe(m => m.StartsWith("/run/meshstead/ro/", StringComparison.Ordinal), "the forwarder mapped a file of the merged root");
        Parse.After(run.Stdout, "reply").ShouldBe("reached r8.test status 200", "the forwarder from the lower did not relay");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// A scratch machine has no host socket, so every vsock connect of its forwarder fails after it has started (the connect is
    /// asynchronous: the failure arrives in the forwarder's loop, not from <c>connect()</c>). Each client is answered 503 with the
    /// forwarder's sentence and the core is never reached, though the client had already written its request: five POSTs with a 20 KB
    /// body and a <c>CONNECT</c>. This pins the connect-failure branch of the forwarder. It does not pin the forwarder's drain of what
    /// the client sent before the 503 (the drain keeps the close from being a reset): the 503 is followed by a FIN, which reaches the
    /// client before any reset, so a client reading in order sees the same with the drain gone (measured: with the drain and the FIN both
    /// gone, the guest's answer was unchanged; the failure seems to reach the forwarder before the client's bytes do).
    /// </summary>
    [Fact]
    public async Task a_failed_vsock_connect_is_a_503_with_the_sentence_and_never_reaches_the_core()
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Scratch);

        var run = await rig.RunAsync(key, $$"""
            for i in 1 2 3 4 5; do
              curl -s -S --max-time 10 -x http://127.0.0.1:3128 -w '\nstatus %{http_code}\n' -d "$(head -c 20000 /dev/zero | tr '\0' x)" http://s.test/
            done
            answer=$(printf 'CONNECT a.test:443 HTTP/1.1\r\nHost: a.test:443\r\n\r\n' | timeout 5 socat - TCP:127.0.0.1:3128 | tr -d '\r')
            echo "$answer" | sed -n '1p;$p'
            """);

        Fact($"failed_vsock_connect: {run.Stdout.Replace('\n', '|')} {run.Stderr.Replace('\n', '|')}");
        const string Sentence = "the workspace's network relay isn't running";
        run.Stdout.ShouldBe(string.Concat(Enumerable.Repeat($"{Sentence}\nstatus 503\n", 5)) + $"HTTP/1.1 503 Service Unavailable\n{Sentence}\n",
            "a client was not answered 503 with the sentence over a vsock connect that failed");
        core.Preambles.ShouldBeEmpty("the core was reached from a machine with no socket");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// No command the agent starts holds the listener on 127.0.0.1:3128: a 10001 command and a root command each look at their own
    /// descriptors (<c>/proc/$$/fd</c>) for the socket of the LISTEN entry of port 3128. A command that held it could <c>accept()</c>
    /// the proxy connections of every other command (in a room, other people's). This is the production path whole: the agent's first
    /// descriptor made at boot is 3, the forwarder's, so the listener is moved to 5 as a close-on-exec copy and handed on only to the
    /// forwarder (which the row's control shows: the agent holds it on 5, past both of the forwarder's numbers, and the forwarder's pid holds it on 3).
    /// </summary>
    [Fact]
    public async Task no_command_inherits_the_listener()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        // The listener's inode (the LISTEN entry of 127.0.0.1:3128 in /proc/net/tcp), the commands' count of descriptors on it, and who holds it.
        const string Probe = "inode=$(awk '$2 == \"0100007F:0C38\" && $4 == \"0A\" { print $10 }' /proc/net/tcp); echo \"inode $inode\"; "
            + "echo \"held $(ls -l /proc/$$/fd | grep -c \"socket:\\[$inode\\]\")\"";
        GuestRun agent = new(null, "", "");
        for (var i = 0; i < 50; i++)
        {
            agent = await vm.ShAsync(ExecUser.Agent, Probe);
            if (Parse.After(agent.Stdout, "inode").Length > 0) break;
            await Task.Delay(100);
        }
        var root = await vm.ShAsync(ExecUser.Root, Probe);
        // The same for the socket file's listener: its inode is the one /proc/net/unix lists at the path in the listening state.
        const string SocketProbe = "inode=$(awk '$8 == \"/run/meshstead/egress.sock\" && $4 == \"00010000\" { print $7 }' /proc/net/unix); echo \"inode $inode\"; "
            + "echo \"held $(ls -l /proc/$$/fd | grep -c \"socket:\\[$inode\\]\")\"; ";
        var agentSocket = await vm.ShAsync(ExecUser.Agent, SocketProbe);
        var rootSocket = await vm.ShAsync(ExecUser.Root, SocketProbe
            + "for p in /proc/[0-9]*; do for f in $p/fd/*; do [ \"$(readlink \"$f\")\" = \"socket:[$inode]\" ] && echo \"holder $(stat -c %u $p) ${f##*/}\"; done; done 2>/dev/null | sort");
        Parse.After(agentSocket.Stdout, "inode").ShouldNotBeEmpty("the precondition: the socket file is listening");
        Parse.After(agentSocket.Stdout, "held").ShouldBe("0", "a 10001 command inherited the socket's listener");
        Parse.After(rootSocket.Stdout, "held").ShouldBe("0", "a root command inherited the socket's listener");
        rootSocket.Stdout.Split('\n').Where(l => l.StartsWith("holder ", StringComparison.Ordinal)).ToList().ShouldBe(["holder 0 6", "holder 10002 4"],
            "the precondition: the agent holds the socket's listener off the forwarder's numbers, and the forwarder has it on 4");
        var holders = await vm.ShAsync(ExecUser.Root, "inode=$(awk '$2 == \"0100007F:0C38\" && $4 == \"0A\" { print $10 }' /proc/net/tcp); "
            + "for p in /proc/[0-9]*; do for f in $p/fd/*; do [ \"$(readlink \"$f\")\" = \"socket:[$inode]\" ] && echo \"holder $(stat -c %u $p) ${f##*/}\"; done; done 2>/dev/null | sort");

        Fact($"no_command_inherits_the_listener: agent {agent.Stdout.Replace('\n', '|')} root {root.Stdout.Replace('\n', '|')} holders {holders.Stdout.Replace('\n', '|')}");
        Parse.After(agent.Stdout, "inode").ShouldNotBeEmpty("the precondition: the forwarder's port is listening");
        Parse.After(agent.Stdout, "held").ShouldBe("0", "a 10001 command inherited the listener");
        Parse.After(root.Stdout, "held").ShouldBe("0", "a root command inherited the listener");
        // The control: the agent (root) holds the listener on 5, the forwarder (10002) on 3, and nothing else does. A boot where the
        // agent's listener is not made on 3 would no longer take the move path this row is for.
        holders.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList().ShouldBe(["holder 0 5", "holder 10002 3"],
            "the precondition: the listener is moved off descriptor 3 in the agent, and the forwarder has it on 3");
    }

    /// <summary>
    /// A container has the workspace's network socket as a file, and so has a VM: the agent's own, at the same path, in a person's machine and
    /// a room's. It is root's, and a room's command can neither remove nor replace it; a request down it reaches the core with the machine's
    /// key, before and after the forwarder is killed; and what a client is connected to is always the agent's listener, never a command's.
    /// </summary>
    [Theory]
    [InlineData(MachineKind.Person)]
    [InlineData(MachineKind.Room)]
    public async Task a_vm_has_the_network_socket_a_container_has(MachineKind kind)
    {
        kvm.RequireOrSkip();
        await using var core = new StubCore();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(kind);
        const string Ask = "curl -s -S --max-time 30 --unix-socket /run/meshstead/egress.sock -w '\\nstatus %{http_code}\\n'";

        var run = await rig.RunAsync(key, $$"""
            stat -c '%a %U %F' /run/meshstead/egress.sock
            stat -c '%a %U %F' /run/meshstead
            {{Ask}} http://before.test/x
            python3 -I -c '
            import socket, struct
            s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            s.connect("/run/meshstead/egress.sock")
            pid, uid, gid = struct.unpack("3i", s.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
            print("peer", uid, open("/proc/%d/comm" % pid).read().strip())
            '
            rm -f /run/meshstead/egress.sock 2>/dev/null && echo removed
            mv /run/meshstead/egress.sock /tmp/x 2>/dev/null && echo moved
            ln -sf /tmp/x /run/meshstead/egress.sock 2>/dev/null && echo linked
            chmod 0600 /run/meshstead/egress.sock 2>/dev/null && echo chmodded
            python3 -I -c '
            import socket
            s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            try:
                s.bind("/run/meshstead/egress.sock")
                print("bound")
            except OSError as e:
                print("bind", e.errno)
            '
            stat -c '%a %U %F' /run/meshstead/egress.sock
            """);

        Fact($"socket {kind}: {run.Stdout.Replace('\n', '|')} {run.Stderr.Replace('\n', '|')}");
        run.Stdout.ShouldBe("666 root socket\n755 root directory\nreached before.test\nstatus 200\npeer 0 guest-agent\nbind 98\n666 root socket\n", run.Stderr);

        // A room's command has no root of its own to kill the forwarder with: the host does it in both machines, the service's own way.
        var killed = await rig.RootAsync("""
            old=$(pgrep -u 10002 -o)
            kill -9 "$old"
            for t in $(seq 200); do
              new=$(pgrep -u 10002 -o)
              [ -n "$new" ] && [ "$new" != "$old" ] && break
              sleep 0.05
            done
            echo "pids $old $new"
            """);
        var pids = Parse.After(killed, "pids").Split(' ');
        pids.Length.ShouldBe(2, "control: a forwarder ran after the kill: " + killed);
        pids[1].ShouldNotBe(pids[0], "control: the forwarder was started again");
        var after = await rig.RunAsync(key, $"{Ask} http://after.test/; {Curl} http://proxied.test/");

        after.Stdout.ShouldBe("reached after.test\nstatus 200\nreached proxied.test\nstatus 200\n", after.Stderr);
        core.Preambles.Select(p => (p.Key, p.Kind, p.Host, p.Port)).ToList().ShouldBe(
            [(key, EgressKind.Http, "before.test", 443), (key, EgressKind.Http, "after.test", 443), (key, EgressKind.Http, "proxied.test", 80)]);
        rig.Audit().ShouldBeEmpty();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}

/// <summary>
/// A stand-in for the core's egress listener: it reads each preamble with the tests' egress token and keeps it, refuses
/// <see cref="Refused"/> (<see cref="EgressRefusal.Local"/>) and allows every other host. An allowed connection is answered as a web
/// server that says which host it was asked for; or, with <c>dial</c>, it is joined to the real host and port.
/// </summary>
internal sealed class StubCore : IAsyncDisposable
{
    public const string Refused = "refused.test";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<IDisposable> _held = [];
    private readonly bool _dial;
    private readonly Task _loop;

    public StubCore(bool dial = false)
    {
        _dial = dial;
        _listener.Start();
        _loop = AcceptAsync();
    }

    public string Address => "127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);

    /// <summary>Every preamble read, in order.</summary>
    public ConcurrentQueue<EgressPreamble> Preambles { get; } = new();

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _held.Add(client);
                _ = ServeAsync(client);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            var line = await ReadUntilAsync(stream, "\n"u8.ToArray(), EgressWire.MaxPreambleBytes);
            if (line is null || !EgressWire.TryParsePreamble(line, SandboxEgressArgs.Token, out var preamble))
            {
                client.Dispose();
                return;
            }
            Preambles.Enqueue(preamble);
            if (preamble.Host == Refused)
            {
                await stream.WriteAsync(EgressWire.FormatAnswer(EgressAnswer.No(EgressRefusal.Local)), _stop.Token);
                client.Dispose();
                return;
            }
            await stream.WriteAsync(EgressWire.FormatAnswer(EgressAnswer.Ok), _stop.Token);
            if (_dial)
            {
                var upstream = new TcpClient();
                _held.Add(upstream);
                await upstream.ConnectAsync(preamble.Host, preamble.Port, _stop.Token);
                await Task.WhenAll(PipeAsync(client.Client, upstream.Client), PipeAsync(upstream.Client, client.Client));
                client.Dispose();
                upstream.Dispose();
                return;
            }
            // A plain-http request is passed on as it came; a tunnel's first bytes are the guest's own request: either way, one head.
            if (await ReadUntilAsync(stream, "\r\n\r\n"u8.ToArray(), 65536) is null)
            {
                client.Dispose();
                return;
            }
            var body = Encoding.ASCII.GetBytes($"reached {preamble.Host}");
            var head = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync((byte[])[.. Encoding.ASCII.GetBytes(head), .. body], _stop.Token);
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
        {
            client.Dispose();
        }
    }

    /// <summary>The bytes up to and including <paramref name="end"/>, read one at a time; null at the stream's end or past <paramref name="limit"/>.</summary>
    private async Task<byte[]?> ReadUntilAsync(NetworkStream stream, byte[] end, int limit)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < limit && await stream.ReadAsync(one, _stop.Token) == 1)
        {
            bytes.Add(one[0]);
            if (bytes.Count >= end.Length && bytes.TakeLast(end.Length).SequenceEqual(end)) return [.. bytes];
        }
        return null;
    }

    /// <summary>Copies one way until the source ends, then passes the end on as a half-close.</summary>
    private async Task PipeAsync(Socket from, Socket to)
    {
        var buffer = new byte[65536];
        try
        {
            int n;
            while ((n = await from.ReceiveAsync(buffer, SocketFlags.None, _stop.Token)) > 0)
                await to.SendAsync(buffer.AsMemory(0, n), SocketFlags.None, _stop.Token);
            to.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        foreach (var held in _held) held.Dispose();
        await _loop;
    }
}

/// <summary>
/// The agent's listener and its start of the forwarder, on this host (no VM). The listener is the one the agent makes
/// (<see cref="Forwarder.Listen"/>, here on a port of the kernel's choosing), so the rows see what production makes: close-on-exec,
/// and never on the forwarder's descriptor. What each row pins:
/// <list type="bullet">
/// <item>The spawn row: the child finds the listeners on descriptors 3 and 4 (the <c>dup2</c>s), and the agent's own numbers are closed in it:
/// each is close-on-exec from <c>socket()</c> (not the move). Its environment is exactly the forwarder's four variables, its
/// cwd is <c>/</c>, no signal is blocked or ignored.</item>
/// <item>The move row: a listener that is on the forwarder's descriptor is moved off it as a close-on-exec copy. This is the path the
/// agent takes at boot, where the first descriptor made is 3, which a test process cannot arrange: the move is tested on its own
/// (<see cref="Forwarder.OffTarget"/>), and the VM row <c>VmEgressTests.no_command_inherits_the_listener</c> sees the whole.</item>
/// <item>The bind rows: a listener is close-on-exec, and a port that is taken ends the agent (<see cref="Forwarder.Start"/> throws)
/// instead of being retried once commands run.</item>
/// </list>
/// </summary>
public sealed class ForwarderSpawnTests
{
    private const int F_GETFD = 1;
    private const int FD_CLOEXEC = 1;

    [Fact]
    public void the_forwarder_gets_its_listeners_on_descriptors_3_and_4_and_only_its_variables()
    {
        var fd = Forwarder.Listen(0);
        var path = Path.Combine(Path.GetTempPath(), "mstest-sock-" + Guid.NewGuid().ToString("N")[..8]);
        var socket = Forwarder.ListenUnix(path);
        try
        {
            fd.ShouldNotBeOneOf(Forwarder.ListenerFd, Forwarder.SocketFd);
            socket.ShouldNotBeOneOf(Forwarder.ListenerFd, Forwarder.SocketFd);
            SpawnAndRead(fd, socket);
        }
        finally
        {
            _ = Native.close(fd);
            _ = Native.close(socket);
            File.Delete(path);
        }
    }

    private static void SpawnAndRead(int fd, int socket)
    {
        var output = Path.Combine(Path.GetTempPath(), "mstest-spawn-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var script = $"exec > {output} 2>&1; echo \"cwd $(pwd)\"; tr '\\0' '\\n' < /proc/$$/environ | sed 's/^/env /'; "
                + $"echo \"fd3 $(readlink /proc/$$/fd/3)\"; echo \"fd4 $(readlink /proc/$$/fd/4)\"; "
                + $"[ -e /proc/$$/fd/{fd} ] || [ -e /proc/$$/fd/{socket} ] && echo 'own open' || echo 'own closed'; "
                + "awk '/^Sig(Blk|Ign):/ { print $1, $2 }' /proc/$$/status";

            var pid = Forwarder.Spawn(["/bin/sh", "-c", script], Forwarder.Environment, fd, socket);
            pid.ShouldBeGreaterThan(0, "the child did not start");
            Forwarder.Wait(pid);

            var text = File.ReadAllText(output);
            Parse.After(text, "fd3").ShouldBe(new FileInfo($"/proc/self/fd/{fd}").LinkTarget, "the child's descriptor 3 is not the listener: " + text);
            Parse.After(text, "fd4").ShouldBe(new FileInfo($"/proc/self/fd/{socket}").LinkTarget, "the child's descriptor 4 is not the socket's listener: " + text);
            Parse.After(text, "own").ShouldBe("closed", "a listener is open in the child on the agent's own number too");
            text.Split('\n').Where(l => l.StartsWith("env ", StringComparison.Ordinal)).Select(l => l[4..]).ToList()
                .ShouldBe(["MESHSTEAD_EGRESS_LISTEN_FD=3", "MESHSTEAD_EGRESS_SOCKET_FD=4", "MESHSTEAD_EGRESS_VSOCK=2:3128", "LC_ALL=C"], "the child's environment is not exactly the forwarder's");
            Parse.After(text, "cwd").ShouldBe("/");
            Parse.After(text, "SigBlk:").ShouldBe("0000000000000000", "the child starts with signals blocked");
            Parse.After(text, "SigIgn:").ShouldBe("0000000000000000", "the child starts with signals ignored");
        }
        finally
        {
            File.Delete(output);
        }
    }

    /// <summary>A listener made by the agent is close-on-exec: no command the agent starts inherits it.</summary>
    [Fact]
    public void the_listener_is_close_on_exec()
    {
        var fd = Forwarder.Listen(0);
        try
        {
            (Native.fcntl(fd, F_GETFD, 0) & FD_CLOEXEC).ShouldBe(FD_CLOEXEC, "a command the agent starts would inherit the listener");
        }
        finally
        {
            _ = Native.close(fd);
        }
    }

    /// <summary>
    /// A listener that is on the forwarder's descriptor is moved to another number, and the copy is close-on-exec: the agent's own
    /// descriptor must not be the forwarder's (a <c>dup2</c> onto itself would change nothing), and it must not leak into commands.
    /// </summary>
    [Fact]
    public void a_listener_on_the_forwarders_descriptor_is_moved_off_it_close_on_exec()
    {
        var fd = Forwarder.Listen(0);
        var moved = -1;
        try
        {
            var inode = new FileInfo($"/proc/self/fd/{fd}").LinkTarget;
            moved = Forwarder.OffTarget(fd, fd);
            moved.ShouldNotBe(fd, "the listener stayed on the descriptor it was to leave");
            // Another thread of the test host may have opened something on the freed number by now: it is not the listener.
            new FileInfo($"/proc/self/fd/{fd}").LinkTarget.ShouldNotBe(inode, "the descriptor it left is still open");
            new FileInfo($"/proc/self/fd/{moved}").LinkTarget.ShouldBe(inode, "the moved descriptor is not the listener");
            (Native.fcntl(moved, F_GETFD, 0) & FD_CLOEXEC).ShouldBe(FD_CLOEXEC, "the moved listener is not close-on-exec: every command would inherit it");
        }
        finally
        {
            _ = Native.close(moved >= 0 ? moved : fd);
        }
    }

    /// <summary>
    /// The socket file's listener, as the agent makes it: a listening stream socket at the path, anyone's to connect to, close-on-exec, and a
    /// path that is taken ends the agent rather than being replaced or retried.
    /// </summary>
    [Fact]
    public void the_socket_is_made_for_everyone_close_on_exec_and_a_taken_path_ends_the_agent()
    {
        var path = Path.Combine(Path.GetTempPath(), "mstest-sock-" + Guid.NewGuid().ToString("N")[..8]);
        var fd = Forwarder.ListenUnix(path);
        try
        {
            File.GetUnixFileMode(path).ShouldBe((UnixFileMode)Convert.ToInt32("666", 8));
            (Native.fcntl(fd, F_GETFD, 0) & FD_CLOEXEC).ShouldBe(FD_CLOEXEC, "a command the agent starts would inherit the socket's listener");
            using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                client.Connect(new UnixDomainSocketEndPoint(path));
            Should.Throw<IOException>(() => Forwarder.ListenUnix(path), "control: the path is taken");
            Should.Throw<IOException>(() => Forwarder.Start(Heads.ForThisMachine(), 0, path), "the agent went on without its socket");
            Should.Throw<IOException>(() => Forwarder.ListenUnix("/tmp/" + new string('x', 108)), "a path longer than an address holds was cut short");
        }
        finally
        {
            _ = Native.close(fd);
            File.Delete(path);
        }
    }

    /// <summary>A listener on either of the forwarder's descriptors is moved past both, so neither <c>dup2</c> can take the other's source.</summary>
    [Fact]
    public void a_listener_is_moved_past_every_descriptor_it_must_not_be_on()
    {
        var fd = Forwarder.Listen(0);
        var moved = Forwarder.OffTarget(fd, fd, fd + 7);
        try
        {
            moved.ShouldBeGreaterThan(fd + 7);
            (Native.fcntl(moved, F_GETFD, 0) & FD_CLOEXEC).ShouldBe(FD_CLOEXEC);
        }
        finally
        {
            _ = Native.close(moved);
        }
    }

    /// <summary>
    /// A port that is taken at the agent's start ends the agent (guest-init then powers the guest off). It is not retried later:
    /// by then commands run, and one of them could have taken the port and would answer the proxy's clients.
    /// </summary>
    [Fact]
    public void a_taken_port_ends_the_agent_and_is_not_retried()
    {
        using var taken = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        taken.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        taken.Listen();
        var port = (ushort)((IPEndPoint)taken.LocalEndPoint!).Port;

        Should.Throw<IOException>(() => Forwarder.Listen(port), "control: the port is taken");
        Should.Throw<IOException>(() => Forwarder.Start(Heads.ForThisMachine(), port), "the agent went on without its port");
    }
}
