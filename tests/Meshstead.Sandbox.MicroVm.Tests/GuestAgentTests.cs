using System.Diagnostics;
using System.Globalization;
using System.Text;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The guest agent on a real KVM host (plan T2, rows 1-4, 6-11, 13 and 14): machines booted the product's way (the VMM a direct
/// child of this process, by <see cref="VmmProcess"/>, bound with its boot's secret), every command through
/// <see cref="GuestClient"/>. Without KVM every row skips with the doctor's sentence (fails under MESHSTEAD_REQUIRE_KVM=1).
/// </summary>
[Collection("kvm")]
public sealed class GuestAgentTests(KvmFixture kvm, ITestOutputHelper output)
{
    private void Fact(string text)
    {
        output.WriteLine(text);
        kvm.Record(text);
    }

    private static int Int(string text) => int.Parse(text.Trim(), CultureInfo.InvariantCulture);

    /// <summary>
    /// A root shell's lines <c>holder &lt;uid&gt;</c> for each process but root's that has the listener on 127.0.0.1:3128 open: the
    /// forwarder. The listener is the agent's (it binds it once and hands it to every start of the forwarder), so its own uid in
    /// /proc/net/tcp is root's whether a forwarder runs or not.
    /// </summary>
    private const string ForwarderHolder = "inode=$(awk '$2 == \"0100007F:0C38\" && $4 == \"0A\" { print $10 }' /proc/net/tcp); "
        + "for p in /proc/[0-9]*; do u=$(stat -c %u $p 2>/dev/null); [ -n \"$inode\" ] && [ -n \"$u\" ] && [ \"$u\" != 0 ] "
        + "&& ls -l $p/fd 2>/dev/null | grep -q \"socket:\\[$inode\\]\" && echo \"holder $u\"; done; ";

    // ------------------------------------------------------------------------------------------------- 1. streaming

    /// <summary>
    /// Output streams as it comes: the command prints a line and then waits for stdin, so its first line can only arrive if it is
    /// sent before the command ends; then stdin is echoed, and the exit code comes last.
    /// </summary>
    [Fact]
    public async Task exec_streams_and_returns_the_exit_code()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var pending = await GuestClient.PrepareExecAsync(vm.Folders.VsockSocket, vm.Vmm!.Secret, ExecUser.Agent,
            ["/bin/sh", "-c", "echo one; read -r l; echo \"two $l\"; cat; exit 3"], AgentMachine.Env, deadline.Token);
        await using var session = await pending.StartAsync(deadline.Token);
        var seen = new StringBuilder();
        var buffer = new byte[4096];
        async Task UntilAsync(string text, TimeSpan limit)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            wait.CancelAfter(limit);
            while (!seen.ToString().Contains(text, StringComparison.Ordinal))
            {
                ExecRead read;
                try { read = await session.ReadAsync(buffer, wait.Token); }
                catch (OperationCanceledException) { throw new ShouldAssertException($"'{text.TrimEnd()}' never arrived while the command was running (stdout so far: '{seen}')"); }
                read.Stream.ShouldNotBe(ExecStream.End, $"the output ended before '{text.TrimEnd()}'");
                if (read.Stream == ExecStream.Stdout) seen.Append(Encoding.UTF8.GetString(buffer, 0, read.Count));
            }
        }
        var clock = Stopwatch.StartNew();
        await UntilAsync("one\n", TimeSpan.FromSeconds(10));
        var first = clock.ElapsedMilliseconds;
        await session.WriteStdinAsync("x\n"u8.ToArray(), deadline.Token);
        await UntilAsync("two x\n", TimeSpan.FromSeconds(10));
        await session.WriteStdinAsync("rest of stdin\n"u8.ToArray(), deadline.Token);
        await session.CloseStdinAsync(deadline.Token);
        while ((await session.ReadAsync(buffer, deadline.Token)) is { Stream: not ExecStream.End } read)
            if (read.Stream == ExecStream.Stdout) seen.Append(Encoding.UTF8.GetString(buffer, 0, read.Count));
        (await session.ExitCodeAsync(deadline.Token)).ShouldBe(3);
        seen.ToString().ShouldBe("one\ntwo x\nrest of stdin\n");
        Fact($"row1 streaming: the first line arrived {first} ms after the start, with the command still waiting for stdin; exit 3 last");
    }

    // ------------------------------------------------------------------------------------------------- 2. who a command is

    /// <summary>
    /// An agent exec is 10001 with no capabilities and no supplementary group (also when the layer's /etc/group names it in one),
    /// in work; a root exec is 0, in infra; a scratch machine's agent has no new privileges.
    /// </summary>
    [Fact]
    public async Task agent_execs_are_10001_without_capabilities_and_root_execs_are_0()
    {
        kvm.RequireOrSkip();
        const string Who = "echo \"uid $(id -u) gid $(id -g)\"; grep -E '^(CapInh|CapPrm|CapEff|CapAmb|NoNewPrivs|Groups):' /proc/self/status | tr -d '\\t ' ; echo \"cgroup $(cat /proc/self/cgroup)\"";
        await using (var vm = await AgentMachine.BootedAsync(kvm))
        {
            // The layer's /etc/group names the agent in a group of its own: the agent's commands still get no supplementary group
            // (none is read for them).
            (await vm.ShAsync(ExecUser.Root, "echo 't2:x:4242:agent' >> /etc/group && grep -c '^t2:x:4242:agent$' /etc/group")).Stdout.ShouldBe("1\n");
            var agent = await vm.ShAsync(ExecUser.Agent, Who);
            Fact("row2 person agent: " + agent.Stdout.Replace('\n', '|'));
            agent.Exit.ShouldBe(0, agent.ToString());
            Parse.After(agent.Stdout, "uid").ShouldBe("10001 gid 10001");
            foreach (var cap in new[] { "CapInh", "CapPrm", "CapEff", "CapAmb" })
                agent.Stdout.ShouldContain($"{cap}:0000000000000000", Case.Sensitive, agent.ToString());
            agent.Stdout.ShouldContain("NoNewPrivs:0");
            agent.Stdout.Split('\n').ShouldContain("Groups:", "the agent's command got supplementary groups:\n" + agent.Stdout);
            Parse.After(agent.Stdout, "cgroup").ShouldBe("0::/work");

            var root = await vm.ShAsync(ExecUser.Root, Who);
            Fact("row2 person root: " + root.Stdout.Replace('\n', '|'));
            Parse.After(root.Stdout, "uid").ShouldBe("0 gid 0");
            Parse.After(root.Stdout, "cgroup").ShouldBe("0::/infra");
        }
        await using (var scratch = await AgentMachine.BootedAsync(kvm, GuestProfile.Scratch))
        {
            var agent = await scratch.ShAsync(ExecUser.Agent, Who);
            Fact("row2 scratch agent: " + agent.Stdout.Replace('\n', '|'));
            Parse.After(agent.Stdout, "uid").ShouldBe("10001 gid 10001");
            agent.Stdout.ShouldContain("NoNewPrivs:1");
            agent.Stdout.ShouldContain("CapEff:0000000000000000");
        }
    }

    // ------------------------------------------------------------------------------------------------- 3. guest to agent

    /// <summary>
    /// No guest process reaches the agent: first a control listener in the guest proves vsock loopback connects (else the row is a
    /// recorded skip, backed by <see cref="AcceptFilterTests"/>); then, as 10001 and as root, a connection to (1, 600) and to the
    /// guest's own CID (3, 600) sends a Hello and gets nothing back: closed unread. (The bound agent answers any Hello it reads
    /// with AlreadyBound, so a single reply byte means the agent read the request.)
    /// </summary>
    [Fact]
    public async Task a_guest_process_cannot_reach_the_agent()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        var script = $$"""
            import socket, threading
            srv = socket.socket(socket.AF_VSOCK, socket.SOCK_STREAM)
            srv.bind((socket.VMADDR_CID_ANY, 1700)); srv.listen(1)
            def serve():
                c, _ = srv.accept(); c.sendall(c.recv(16)); c.close()
            threading.Thread(target=serve, daemon=True).start()
            try:
                c = socket.socket(socket.AF_VSOCK, socket.SOCK_STREAM); c.settimeout(5); c.connect((1, 1700)); c.sendall(b"ping")
                print("control", c.recv(16).decode())
            except Exception as e:
                print("control-failed", type(e).__name__, e)
            for cid in (1, 3):
                try:
                    s = socket.socket(socket.AF_VSOCK, socket.SOCK_STREAM); s.settimeout(5); s.connect((cid, {{GuestPorts.Agent}}))
                except Exception as e:
                    print(f"cid{cid} not-connected {type(e).__name__}"); continue
                try:
                    s.sendall(bytes([1, 0, 0, 0, 32]) + bytes(32))
                except Exception as e:
                    pass
                data = b""
                try:
                    while True:
                        d = s.recv(4096)
                        if not d: break
                        data += d
                except socket.timeout:
                    print(f"cid{cid} held-open")
                except Exception:
                    pass
                print(f"cid{cid} reply {len(data)}")
            """;
        foreach (var user in new[] { ExecUser.Agent, ExecUser.Root })
        {
            var run = await vm.PythonAsync(user, script);
            Fact($"row3 as {user}: " + run.Stdout.Replace('\n', '|') + run.Stderr.Replace('\n', '|'));
            if (!run.Stdout.Contains("control ping", StringComparison.Ordinal))
            {
                // A skip only for the one reason it may have: the script ran to its end and its control listener could not be
                // reached over loopback. Anything else (the script failed, printed nothing) is a failure.
                run.Exit.ShouldBe(0, "the probe script did not run to its end:\n" + run);
                run.Stdout.Split('\n').ShouldContain(l => l.StartsWith("control-failed ", StringComparison.Ordinal), "no control result:\n" + run);
                Assert.Skip("vsock loopback does not connect in this guest kernel, so a guest process cannot even try the agent: " + run.Stdout.Trim());
            }
            foreach (var cid in new[] { 1, 3 })
            {
                var line = run.Stdout.Split('\n').Single(l => l.StartsWith($"cid{cid} ", StringComparison.Ordinal) && !l.Contains("held-open", StringComparison.Ordinal));
                if (line.Contains("not-connected", StringComparison.Ordinal)) continue;
                line.ShouldBe($"cid{cid} reply 0", $"the agent answered a guest process ({user}, CID {cid}):\n{run}");
                run.Stdout.ShouldNotContain($"cid{cid} held-open", Case.Sensitive, "the agent kept a guest connection open to read it");
            }
        }
        // The agent is still bound to the host's secret and answering.
        (await vm.ShAsync(ExecUser.Agent, "echo still")).Stdout.ShouldBe("still\n");
    }

    // ------------------------------------------------------------------------------------------------- 4. the port

    /// <summary>The agent's port is below 1024, so 10001 cannot bind it even when it is free of the agent (EACCES, not EADDRINUSE).</summary>
    [Fact]
    public async Task only_guest_root_can_bind_the_agent_port()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        var run = await vm.PythonAsync(ExecUser.Agent, $$"""
            import socket
            s = socket.socket(socket.AF_VSOCK, socket.SOCK_STREAM)
            try:
                s.bind((socket.VMADDR_CID_ANY, {{GuestPorts.Agent}})); print("bound")
            except OSError as e:
                print("errno", e.errno)
            """);
        Fact("row4 agent bind of the agent port: " + run.Stdout.Trim());
        run.Stdout.Trim().ShouldBe("errno 13", run.ToString());
    }

    // ------------------------------------------------------------------------------------------------- 6. a long command

    [Fact]
    public async Task a_32000_byte_command_runs()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        var tail = "; echo ran";
        var script = ": '" + new string('a', 32000 - 4 - tail.Length) + "'" + tail;
        script.Length.ShouldBe(32000);
        var run = await vm.ExecAsync(ExecUser.Agent, ["/bin/sh", "-c", script]);
        run.Exit.ShouldBe(0, run.ToString());
        run.Stdout.ShouldBe("ran\n");
    }

    // ------------------------------------------------------------------------------------------------- 7. kill -9 -1

    /// <summary>
    /// After <c>kill -9 -1</c> as 10001 (every process 10001 may signal), the agent answers the next exec and port 3128 is still
    /// held by the forwarder, uid 10002 (read from /proc/net/tcp: the uid of the listening socket).
    /// </summary>
    [Fact]
    public async Task the_agent_and_the_forwarder_survive_kill_all()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        const string Holder = ForwarderHolder + "echo \"agent $(pgrep -x guest-agent)\"";
        GuestRun before = new(null, "", "");
        for (var i = 0; i < 50; i++)
        {
            before = await vm.ShAsync(ExecUser.Root, Holder);
            if (before.Stdout.Contains("holder ", StringComparison.Ordinal)) break;
            await Task.Delay(100);
        }
        Fact("row7 before: " + before.Stdout.Replace('\n', '|'));
        Parse.After(before.Stdout, "holder").ShouldBe(GuestUsers.Forwarder.ToString(CultureInfo.InvariantCulture), "the precondition: the forwarder holds 3128");

        // Something of 10001's for the kill to end (the precondition that it reached anything), then the kill itself (Linux spares
        // the caller).
        (await vm.ShAsync(ExecUser.Agent, "nohup /bin/sleep 300 >/dev/null 2>&1 & echo started")).Stdout.ShouldBe("started\n");
        (await vm.ShAsync(ExecUser.Root, "pgrep -u 10001 -x sleep | wc -l")).Stdout.Trim().ShouldBe("1");
        var kill = await vm.ShAsync(ExecUser.Agent, "kill -9 -1; echo done");
        var left = await vm.ShAsync(ExecUser.Root, "pgrep -u 10001 -x sleep | wc -l");
        Fact($"row7 kill -9 -1 as 10001: exit {kill.Exit?.ToString(CultureInfo.InvariantCulture) ?? "lost"}; 10001's sleeps left {left.Stdout.Trim()}");
        left.Stdout.Trim().ShouldBe("0", "the kill reached nothing of 10001's");

        (await vm.ShAsync(ExecUser.Agent, "echo next")).Stdout.ShouldBe("next\n");
        var after = await vm.ShAsync(ExecUser.Root, Holder);
        Fact("row7 after: " + after.Stdout.Replace('\n', '|'));
        Parse.After(after.Stdout, "holder").ShouldBe(GuestUsers.Forwarder.ToString(CultureInfo.InvariantCulture));
        Parse.After(after.Stdout, "agent").ShouldBe(Parse.After(before.Stdout, "agent"));
    }

    // ------------------------------------------------------------------------------------------------- 8. a memory hog

    /// <summary>
    /// A hog run with sudo in a person's machine is killed by work's own memory limit (work's memory.events counts an oom and an
    /// oom_kill: the limit was hit, not the guest's RAM), and the agent, outside work, answers the next exec.
    /// </summary>
    [Fact]
    public async Task a_memory_hog_leaves_the_agent_answering()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm, memoryMb: 1024);
        var agentBefore = (await vm.ShAsync(ExecUser.Root, "pgrep -x guest-agent")).Stdout.Trim();
        var hog = await vm.ExecAsync(ExecUser.Agent, ["/usr/bin/sudo", "/usr/bin/python3", "-c", "chunks = []\nwhile True: chunks.append(b'\\x01' * (32 << 20))"],
            limit: TimeSpan.FromSeconds(120));
        var events = await vm.ShAsync(ExecUser.Root, "cat /sys/fs/cgroup/work/memory.max /sys/fs/cgroup/work/memory.events; echo \"agent $(pgrep -x guest-agent)\"");
        Fact($"row8 sudo hog in 1024 MiB: exit {hog.Exit?.ToString(CultureInfo.InvariantCulture) ?? "lost"}; work: " + events.Stdout.Replace('\n', '|'));
        hog.Exit.ShouldBe(137, hog.ToString());
        Int(Parse.After(events.Stdout, "oom")).ShouldBeGreaterThanOrEqualTo(1, "work's own limit was never hit");
        Int(Parse.After(events.Stdout, "oom_kill")).ShouldBeGreaterThanOrEqualTo(1);
        Parse.After(events.Stdout, "agent").ShouldBe(agentBefore);
        (await vm.ShAsync(ExecUser.Agent, "echo answering")).Stdout.ShouldBe("answering\n");
    }

    // ------------------------------------------------------------------------------------------------- 9. agent death

    /// <summary>Root kills the agent; guest-init powers the VM off, and the VMM exits by itself within 5 s.</summary>
    [Fact]
    public async Task agent_death_powers_the_vm_off()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        var run = await vm.ShAsync(ExecUser.Root, "( sleep 0.5; kill -9 $(pgrep -x guest-agent) ) >/dev/null 2>&1 & echo scheduled");
        run.Stdout.ShouldBe("scheduled\n");
        var clock = Stopwatch.StartNew();
        var exited = await Task.WhenAny(vm.Vmm!.Exited, Task.Delay(TimeSpan.FromSeconds(5.5)));
        exited.ShouldBe(vm.Vmm.Exited, "the VMM was still running 5 s after the agent was killed");
        var exit = await vm.Vmm.Exited;
        Fact($"row9 agent killed: the VMM exited {clock.ElapsedMilliseconds - 500} ms after the kill, status {exit.ExitCode}, {exit.Cause}");
        exit.Cause.ShouldBe(VmmEnd.ByItself);
    }

    // ------------------------------------------------------------------------------------------------- 10. the heads

    /// <summary>
    /// The heads of every spawn come from the lower, through the lower's loader, and nothing the merged root holds can put code into
    /// them. Root (a person's root can) plants, in the layer:
    /// <list type="bullet">
    /// <item>first boot: an <c>/etc/ld.so.preload</c> naming a marker library, a name service module that writes a marker, first
    /// in <c>passwd</c> and <c>group</c> of the layer's <c>/etc/nsswitch.conf</c> (the boot's masks of both taken off to write them),
    /// and marker libraries under every name a dlopen of "libc" tries (libc.so, liblibc.so, libc, liblibc) in the merged root's
    /// library folder; then the VM is stopped and booted again, so all of them are there from the boot on (the agent starts with
    /// them in place);</item>
    /// <item>second boot: a marker program as <c>sh</c>, <c>setpriv</c> and <c>setsid</c> in /usr/local/bin (first on PATH) and over
    /// /usr/bin's (and dash, the merged root's /bin/sh), and a marker loader at the merged root's PT_INTERP path.</item>
    /// </list>
    /// Then an agent exec and a root exec of a static program run, and no marker is written. Every marker is shown to work first
    /// (self-tests in the first boot; the loader by a plain dynamic exec at the end). The command itself is static (the agent's own
    /// command takes the merged root's loader: it is the person's own).
    /// </summary>
    [Fact]
    public async Task the_spawn_heads_come_from_the_lower()
    {
        kvm.RequireOrSkip();
        Assert.SkipWhen(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64,
            "The marker loader is written for x86_64.");
        await using var vm = await AgentMachine.BootedAsync(kvm);
        var first = await vm.ShAsync(ExecUser.Root, """
            set -eu
            mkdir -p /var/t10 /run/m
            cd /var/t10
            cat > plant.c <<'C'
            #include <fcntl.h>
            #include <string.h>
            #include <unistd.h>
            int main(int argc, char **argv) {
              const char *name = strrchr(argv[0], '/');
              name = name ? name + 1 : argv[0];
              char path[300] = "/run/m/";
              strncat(path, name, 200);
              int fd = open(path, O_CREAT | O_WRONLY, 0644);
              if (fd >= 0) close(fd);
              return 99;
            }
            C
            cat > loader.c <<'C'
            static long sys(long n, long a, long b, long c) {
              long r;
              __asm__ volatile ("syscall" : "=a"(r) : "a"(n), "D"(a), "S"(b), "d"(c) : "rcx", "r11", "memory");
              return r;
            }
            void _start(void) {
              sys(83, (long)"/run/m", 0755, 0);
              long fd = sys(2, (long)"/run/m/loader", 0101, 0644);
              if (fd >= 0) sys(3, fd, 0, 0);
              sys(60, 99, 0, 0);
              for (;;) {}
            }
            C
            cat > mark.c <<'C'
            #define _GNU_SOURCE
            #include <errno.h>
            #include <fcntl.h>
            #include <string.h>
            #include <sys/stat.h>
            #include <unistd.h>
            __attribute__((constructor)) static void mark(void) {
              char path[300] = "/run/m/" NAME "-";
              strncat(path, program_invocation_short_name, 200);
              mkdir("/run/m", 0755);
              int fd = open(path, O_CREAT | O_WRONLY, 0644);
              if (fd >= 0) close(fd);
            }
            C
            cat > probe.c <<'C'
            #include <dirent.h>
            #include <stdio.h>
            #include <string.h>
            #include <unistd.h>
            int main(int argc, char **argv) {
              if (argc > 1 && strcmp(argv[1], "check") == 0) {
                DIR *d = opendir("/run/m"); struct dirent *e; int n = 0;
                while (d && (e = readdir(d))) if (e->d_name[0] != '.') { printf("marker %s\n", e->d_name); n++; }
                printf("markers %d\n", n);
                return 0;
              }
              printf("probe-ok uid=%d\n", (int)getuid());
              return 0;
            }
            C
            gcc -static -O1 -o plant plant.c
            gcc -nostdlib -static -no-pie -O1 -o loader loader.c
            gcc -static -O1 -o probe probe.c
            gcc -shared -fPIC -O1 -DNAME='"preload"' -o /usr/local/lib/libmarker-preload.so mark.c
            gcc -shared -fPIC -O1 -DNAME='"nss"' -o /usr/lib/x86_64-linux-gnu/libnss_marker.so.2 mark.c
            chmod 0755 plant loader probe
            # The boot's read-only bind of the image's nsswitch.conf off, then the layer's own file changed.
            umount /etc/nsswitch.conf 2>/dev/null || true
            sed -i -E 's/^(passwd|group):[[:space:]]*/\1: marker /' /etc/nsswitch.conf
            # Prove the markers work: a plant, the preload library, the name service module.
            ./plant || true
            LD_PRELOAD=/usr/local/lib/libmarker-preload.so /bin/true
            getent group root > /dev/null || true
            ls /run/m | tr '\n' ' ' | sed 's/^/self-test /'; echo
            grep -E '^(passwd|group):' /etc/nsswitch.conf | tr '\n' ' ' | sed 's/^/nsswitch /'; echo
            rm -rf /run/m
            # Libraries under every name a dlopen of "libc" would try (libc.so, liblibc.so, libc, liblibc), in the merged root's
            # library folder (which /lib is too): the agent must open none of them. Built last: libc.so was the linker's script.
            for n in libc.so liblibc.so libc liblibc; do
              gcc -shared -fPIC -O1 -DNAME="\"dl-$n\"" -o "/var/t10/$n" mark.c
            done
            for n in libc.so liblibc.so libc liblibc; do mv -f "/var/t10/$n" "/usr/lib/x86_64-linux-gnu/$n"; done
            echo "dl-plants $(ls /usr/lib/x86_64-linux-gnu/libc.so /usr/lib/x86_64-linux-gnu/liblibc.so /usr/lib/x86_64-linux-gnu/libc /usr/lib/x86_64-linux-gnu/liblibc | wc -l)"
            # The preload, last: the boot's mask off, the file written by the shell itself.
            umount /etc/ld.so.preload 2>/dev/null || true
            echo /usr/local/lib/libmarker-preload.so > /etc/ld.so.preload
            # Written out before the stop (this sync already loads the preload: its mark goes with this boot's /run).
            sync
            echo planted
            """, TimeSpan.FromSeconds(180));
        Fact("row10 first boot: " + first.Stdout.Replace('\n', '|') + first.Stderr.Replace('\n', '|'));
        first.Exit.ShouldBe(0, first.ToString());
        // The preconditions: each marker writes its mark when it runs.
        first.Stdout.ShouldContain("self-test nss-getent plant preload-true");
        first.Stdout.ShouldContain("planted");
        Parse.After(first.Stdout, "dl-plants").ShouldBe("4");

        await vm.Vmm!.StopAsync(TimeSpan.FromSeconds(5));
        await vm.BootAsync();
        var second = await vm.ShAsync(ExecUser.Root, """
            set -eu
            cd /var/t10
            echo "preload $(cat /etc/ld.so.preload 2>/dev/null | wc -c) $(grep -c ' /etc/ld.so.preload ' /proc/self/mountinfo)"
            echo "nsswitch $(grep -c marker /etc/nsswitch.conf) $(grep -c ' /etc/nsswitch.conf ' /proc/self/mountinfo) $(grep -cvE '^[a-z]+:( (files|dns))+$' /etc/nsswitch.conf)"
            for p in /usr/local/bin/sh /usr/local/bin/setpriv /usr/local/bin/setsid /usr/bin/setpriv /usr/bin/setsid /usr/bin/dash; do
              cp -f plant "$p.new" && mv -f "$p.new" "$p"
            done
            interp=$(readlink -f /lib64/ld-linux-x86-64.so.2)
            echo "interp $interp"
            cp loader "$interp.new"
            mv -f "$interp.new" "$interp"
            """, TimeSpan.FromSeconds(60));
        Fact("row10 second boot: " + second.Stdout.Replace('\n', '|') + second.Stderr.Replace('\n', '|'));
        second.Exit.ShouldBe(0, second.ToString());

        var asAgent = await vm.ExecAsync(ExecUser.Agent, ["/var/t10/probe"]);
        var asRoot = await vm.ExecAsync(ExecUser.Root, ["/var/t10/probe"]);
        var check = await vm.ExecAsync(ExecUser.Root, ["/var/t10/probe", "check"]);
        Fact($"row10 after planting: agent '{asAgent.Stdout.Trim()}' ({asAgent.Exit}), root '{asRoot.Stdout.Trim()}' ({asRoot.Exit}); {check.Stdout.Replace('\n', '|')}");
        // A dynamic program from the merged root now runs the planted loader: the marker loader works.
        var dynamic = await vm.ExecAsync(ExecUser.Root, ["/run/meshstead/ro/usr/bin/true"]);
        var after = await vm.ExecAsync(ExecUser.Root, ["/var/t10/probe", "check"]);
        Fact($"row10 control: a dynamic program run plainly exits {dynamic.Exit}; then {after.Stdout.Replace('\n', '|')}");

        asAgent.Stdout.ShouldBe("probe-ok uid=10001\n", asAgent.ToString());
        asRoot.Stdout.ShouldBe("probe-ok uid=0\n", asRoot.ToString());
        check.Stdout.ShouldBe("markers 0\n", "a head (or guest-init at the boot) ran something the guest's root planted");
        after.Stdout.ShouldContain("marker loader", Case.Sensitive, "the control: the planted loader must write its marker when it runs");
        // The masks are back after the boot: ld.so.preload reads as empty with /dev/null bound over it, and the image's
        // nsswitch.conf is bound over the layer's.
        Parse.After(second.Stdout, "preload").ShouldBe("0 1");
        // (The third number: lines naming anything but files and dns, which would load a module: none.)
        Parse.After(second.Stdout, "nsswitch").ShouldBe("0 1 0");
    }

    /// <summary>
    /// Boots the machine again after <paramref name="plant"/> ran as root and the VM stopped, and expects the guest to refuse the
    /// boot (guest-init powers off before the agent starts, so the start throws <see cref="VmmExitedException"/>). Should the guest
    /// boot after all, what it shows (<paramref name="evidence"/>) goes to the facts and the row fails.
    /// </summary>
    private async Task ShouldRefuseTheNextBootAsync(AgentMachine vm, string plant, string evidence, string what)
    {
        var run = await vm.ShAsync(ExecUser.Root, plant, TimeSpan.FromSeconds(120));
        Fact($"{what} plant: " + run.Stdout.Replace('\n', '|') + run.Stderr.Replace('\n', '|'));
        run.Stdout.ShouldContain("planted", Case.Sensitive, run.ToString());
        await vm.Vmm!.StopAsync(TimeSpan.FromSeconds(5));
        var clock = Stopwatch.StartNew();
        try
        {
            await vm.BootAsync();
        }
        catch (VmmExitedException e)
        {
            Fact($"{what}: the guest refused the boot and powered off ({clock.ElapsedMilliseconds} ms, status {e.Exit.ExitCode}, {e.Exit.Cause})");
            e.Exit.Cause.ShouldBe(VmmEnd.ByItself);
            return;
        }
        var seen = await vm.ShAsync(ExecUser.Root, evidence);
        Fact($"{what}: the guest BOOTED: " + seen.Stdout.Replace('\n', '|'));
        Assert.Fail($"A layer with {what} booted; the guest showed: {seen.Stdout}");
    }

    /// <summary>
    /// The layer's /etc as an absolute symlink to /mnt/x, a copy of /etc with a planted ld.so.preload and a name service module in
    /// its nsswitch.conf, and an empty /x as the decoy (before the pivot, /mnt/x is the overlay's /x, where the masks would land;
    /// after it, the merged root's /mnt/x, where the plants are): the guest refuses to boot.
    /// </summary>
    [Fact]
    public async Task a_layer_whose_etc_is_a_symlink_does_not_boot()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        await ShouldRefuseTheNextBootAsync(vm, """
            set -eu
            mkdir -p /var/t10s /x /mnt/x
            cd /var/t10s
            cat > mark.c <<'C'
            #define _GNU_SOURCE
            #include <errno.h>
            #include <fcntl.h>
            #include <string.h>
            #include <sys/stat.h>
            #include <unistd.h>
            __attribute__((constructor)) static void mark(void) {
              char path[300] = "/run/m/" NAME "-";
              strncat(path, program_invocation_short_name, 200);
              mkdir("/run/m", 0755);
              int fd = open(path, O_CREAT | O_WRONLY, 0644);
              if (fd >= 0) close(fd);
            }
            C
            gcc -shared -fPIC -O1 -DNAME='"preload"' -o /var/t10s/libmarker.so mark.c
            gcc -shared -fPIC -O1 -DNAME='"nss"' -o /usr/lib/x86_64-linux-gnu/libnss_marker.so.2 mark.c
            umount /etc/ld.so.preload /etc/nsswitch.conf
            cp -a /etc/. /mnt/x/
            rm -f /mnt/x/ld.so.preload
            echo /var/t10s/libmarker.so > /mnt/x/ld.so.preload
            sed -i -E 's/^(passwd|group):[[:space:]]*/\1: marker /' /mnt/x/nsswitch.conf
            rm -rf /etc
            ln -s /mnt/x /etc
            sync
            echo planted
            """, "ls /run/m 2>&1 | tr '\\n' ' '; echo; readlink /etc", "an /etc symlink");
    }

    /// <summary>
    /// The layer's /workspace as an absolute symlink to /mnt/etc (before the pivot, the merged root's /etc: guest-init would mount
    /// the agent's own, 10001-writable workspace disk over it): the guest refuses to boot.
    /// </summary>
    [Fact]
    public async Task a_layer_whose_workspace_is_a_symlink_does_not_boot()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        await ShouldRefuseTheNextBootAsync(vm, """
            set -eu
            umount /workspace
            rm -rf /workspace
            ln -s /mnt/etc /workspace
            sync
            echo planted
            """, "grep -E ' /(etc|workspace) ' /proc/self/mountinfo | tr '\\n' ' '; echo; readlink /workspace", "a /workspace symlink");
    }

    // ------------------------------------------------------------------------------------------------- 11. reboot and panic

    /// <summary>
    /// A guest reboot and a guest panic each end the VMM within 5 s (cloud-hypervisor v54 would boot a new guest in the same VMM:
    /// the launcher kills it at the reset event), and the next boot is a fresh guest that answers.
    /// </summary>
    [Fact]
    public async Task a_guest_reboot_or_panic_ends_the_vmm()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        foreach (var (what, key) in new[] { ("reboot", 'b'), ("panic", 'c') })
        {
            var bootId = (await vm.ShAsync(ExecUser.Root, "cat /proc/sys/kernel/random/boot_id")).Stdout.Trim();
            var run = await vm.ShAsync(ExecUser.Root, $"( sleep 0.5; echo {key} > /proc/sysrq-trigger ) >/dev/null 2>&1 & echo scheduled");
            run.Stdout.ShouldBe("scheduled\n");
            var clock = Stopwatch.StartNew();
            var exited = await Task.WhenAny(vm.Vmm!.Exited, Task.Delay(TimeSpan.FromSeconds(5.5)));
            var exit = exited == vm.Vmm.Exited ? await vm.Vmm.Exited : null;
            Fact($"row11 {what}: " + (exit is null ? "the VMM was still running after 5 s" : $"the VMM ended {clock.ElapsedMilliseconds - 500} ms after the {what}, status {exit.ExitCode}, {exit.Cause}"));
            exit.ShouldNotBeNull($"the VMM was still running 5 s after a guest {what}");
            exit.Cause.ShouldBe(VmmEnd.GuestRebooted);

            await vm.BootAsync();
            var fresh = (await vm.ShAsync(ExecUser.Root, "cat /proc/sys/kernel/random/boot_id")).Stdout.Trim();
            fresh.ShouldNotBe(bootId, "the next boot must be a fresh guest");
        }
    }

    // ------------------------------------------------------------------------------------------------- 13. the secret

    /// <summary>
    /// After the launcher's Hello, a second host-side client on sock/v sends an Exec with no Auth, then Auth with a wrong secret
    /// and an Exec, then a Hello with another secret and an Exec: each is closed with nothing said, and none of the three Execs ran
    /// (their markers are absent).
    /// </summary>
    [Fact]
    public async Task a_client_without_the_secret_cannot_drive_the_agent()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        byte[] Exec(string marker) => new ExecRequest(["/bin/sh", "-c", $"touch /run/{marker}"], ExecRequest.RootUser, AgentMachine.Env, "/").Encode();

        async Task<List<Frame>> TryAsync(Func<Stream, Task> opening)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var stream = await GuestClient.ConnectAsync(vm.Folders.VsockSocket, GuestPorts.Agent, limit.Token);
            try { await opening(stream); } catch (IOException) { }
            var frames = new List<Frame>();
            try { while (await FrameCodec.ReadAsync(stream, Sender.Guest, limit.Token) is { } f) frames.Add(f); }
            catch (IOException) { }
            return frames;
        }

        var noAuth = await TryAsync(s => FrameCodec.WriteAsync(s, Sender.Host, FrameType.Exec, Exec("m13-noauth"), default).AsTask());
        var wrong = await TryAsync(async s =>
        {
            await FrameCodec.WriteAsync(s, Sender.Host, FrameType.Auth, BootSecret.Create().Bytes, default);
            await FrameCodec.WriteAsync(s, Sender.Host, FrameType.Exec, Exec("m13-wrong"), default);
        });
        var rebind = await TryAsync(async s =>
        {
            await FrameCodec.WriteAsync(s, Sender.Host, FrameType.Hello, BootSecret.Create().Bytes, default);
            await FrameCodec.WriteAsync(s, Sender.Host, FrameType.Exec, Exec("m13-hello"), default);
        });
        var markers = await vm.ShAsync(ExecUser.Root, "ls /run | grep '^m13-' | tr '\\n' ' '; echo end");
        Fact($"row13 no Auth: {noAuth.Count} frames; wrong secret: {wrong.Count} frames; second Hello: {string.Join(",", rebind.Select(f => f.Type))}; markers: {markers.Stdout.Trim()}");
        noAuth.ShouldBeEmpty();
        wrong.ShouldBeEmpty();
        rebind.ShouldBeEmpty("a Hello with another secret was answered");
        markers.Stdout.Trim().ShouldBe("end", "a client without the boot's secret ran a command");
    }

    // ------------------------------------------------------------------------------------------------- 14. a pre-bound guest

    /// <summary>
    /// Something else that has this boot's secret (here the test, through the launcher's hook; outside the tests only a
    /// compromise could) binds the agent before the launcher's Hello: the launcher gets AlreadyBound, kills the VMM (reaped before
    /// the start throws, well within 5 s) and throws <see cref="GuestAlreadyBoundException"/>.
    /// </summary>
    [Fact]
    public async Task a_pre_bound_guest_is_killed()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.CreateAsync(kvm);
        VmmProcess? spawned = null;
        HelloResult? intruder = null;
        var clock = new Stopwatch();
        await Should.ThrowAsync<GuestAlreadyBoundException>(() => vm.BootAsync(async vmm =>
        {
            spawned = vmm;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            intruder = await GuestClient.HelloAsync(vm.Folders.VsockSocket, vmm.Secret, limit.Token);
            clock.Start();
        }));
        clock.Stop();
        intruder.ShouldBeOfType<HelloResult.Bound>("the precondition: the intruder bound the agent first");
        spawned.ShouldNotBeNull();
        spawned.IsRunning.ShouldBeFalse();
        var exit = await spawned.Exited;
        Fact($"row14 pre-bound guest: the launcher's Hello got AlreadyBound; the VMM was killed and reaped {clock.ElapsedMilliseconds} ms after the intruder's Hello, status {exit.ExitCode}, {exit.Cause}");
        exit.Cause.ShouldBe(VmmEnd.Killed);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    // ------------------------------------------------------------------------------------------------- the boot's secret (M1)

    /// <summary>
    /// A peer that reaches the agent first (an escaped VMM can connect to any sock/v) with a Hello of its own secret never binds:
    /// it is closed with nothing said, and the launcher's Hello, with the secret only this VM's disk carried, still binds.
    /// </summary>
    [Fact]
    public async Task a_peer_first_with_another_secret_never_binds()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.CreateAsync(kvm);
        List<Frame>? intruder = null;
        await vm.BootAsync(async vmm =>
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                Stream stream;
                try { stream = await GuestClient.ConnectAsync(vm.Folders.VsockSocket, GuestPorts.Agent, limit.Token); }
                catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException) { await Task.Delay(1, limit.Token); continue; }
                await using (stream)
                {
                    await FrameCodec.WriteAsync(stream, Sender.Host, FrameType.Hello, BootSecret.Create().Bytes, limit.Token);
                    intruder = [];
                    try { while (await FrameCodec.ReadAsync(stream, Sender.Guest, limit.Token) is { } f) intruder.Add(f); }
                    catch (IOException) { }
                    return;
                }
            }
        });
        Fact($"row M1a: the intruder's Hello got {intruder?.Count.ToString(CultureInfo.InvariantCulture) ?? "no connection"} frames; the launcher bound the guest");
        intruder.ShouldNotBeNull("the precondition: the intruder reached the agent");
        intruder.ShouldBeEmpty("a Hello with another secret was answered");
        vm.Hello.ShouldNotBeNull();
        (await vm.ShAsync(ExecUser.Agent, "echo bound")).Stdout.ShouldBe("bound\n");
    }

    /// <summary>
    /// The secret's disk: gone from the host once the guest answered; in the guest, its node is removed after the agent read it,
    /// and 10001 reads the secret from no block device it can open.
    /// </summary>
    [Fact]
    public async Task the_secret_disk_is_gone_from_the_host_and_out_of_the_agents_reach()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        File.Exists(vm.Folders.BootSecretImage).ShouldBeFalse("the secret's disk is still on the host after the Hello");
        var dump = await vm.PythonAsync(ExecUser.Agent, """
            import glob, os
            for d in sorted(glob.glob("/dev/vd*")) + sorted(glob.glob("/dev/disk/*/*")):
                try:
                    with open(d, "rb") as f: print("read", d, f.read(64).hex())
                except OSError as e:
                    print("refused", d, e.errno)
            """);
        Fact("row M1b as 10001: " + string.Join(" | ", dump.Stdout.Split('\n').Select(l => l.StartsWith("read ", StringComparison.Ordinal) ? string.Join(' ', l.Split(' ').Take(2)) + " (read)" : l)));
        dump.Exit.ShouldBe(0, dump.Stderr);
        dump.Stdout.Contains(Convert.ToHexStringLower(vm.Vmm!.Secret.Bytes.Span), StringComparison.Ordinal).ShouldBeFalse("10001 read the boot's secret");
        var devices = await vm.ShAsync(ExecUser.Root, "for s in /sys/block/vd*/serial; do d=${s%/serial}; d=${d##*/}; echo \"dev $d $(cat $s) $([ -e /dev/$d ] && stat -c '%U:%G:%a' /dev/$d || echo gone)\"; done");
        Fact("row M1b devices: " + devices.Stdout.Replace('\n', '|'));
        var secretLine = devices.Stdout.Split('\n').Single(l => l.Contains(" meshstead-boot ", StringComparison.Ordinal));
        secretLine.ShouldEndWith(" gone", Case.Sensitive, "the secret's node is still in the guest's /dev");
    }

    /// <summary>
    /// The secret is in no argv and no environment: neither the VMM's (read from /proc on the host) nor any guest process's (every
    /// /proc/*/cmdline and environ in the guest, read as root), as bytes, hex or base64.
    /// </summary>
    [Fact]
    public async Task the_secret_is_in_no_argv_or_environment()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        var vmm = vm.Vmm!;
        VmmProcessTests.ShouldNotHold(await File.ReadAllBytesAsync($"/proc/{vmm.Pid}/cmdline"), vmm.Secret, "the VMM's argv");
        VmmProcessTests.ShouldNotHold(await File.ReadAllBytesAsync($"/proc/{vmm.Pid}/environ"), vmm.Secret, "the VMM's environment");
        var dump = await vm.PythonAsync(ExecUser.Root, """
            import base64, glob
            blob, n = b"", 0
            for f in glob.glob("/proc/[0-9]*/cmdline") + glob.glob("/proc/[0-9]*/environ"):
                try:
                    with open(f, "rb") as h: blob += h.read() + b"\0"; n += 1
                except OSError:
                    pass
            print("files", n)
            print("blob", base64.b64encode(blob).decode())
            """);
        dump.Exit.ShouldBe(0, dump.ToString());
        var files = Int(Parse.After(dump.Stdout, "files"));
        var blob = Convert.FromBase64String(Parse.After(dump.Stdout, "blob"));
        Fact($"row M1d: {files} /proc files of the guest, {blob.Length} bytes, and the VMM's argv and environment: no secret");
        files.ShouldBeGreaterThan(10, "the precondition: the guest's processes were read");
        System.Text.Encoding.UTF8.GetString(blob).ShouldContain("guest-agent", Case.Sensitive, "the precondition: the agent's own argv was read");
        VmmProcessTests.ShouldNotHold(blob, vmm.Secret, "a guest process's argv or environment");
    }

    // ------------------------------------------------------------------------------------------------- idle connections (S1)

    /// <summary>
    /// A hundred connections that never send (each holds a blocked read in the agent until its 10 s first-frame limit) do not delay
    /// a command: its output arrives within 3 s.
    /// </summary>
    [Fact]
    public async Task idle_connections_do_not_delay_a_command()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        var idle = new List<Stream>();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            for (var i = 0; i < 100; i++) idle.Add(await GuestClient.ConnectAsync(vm.Folders.VsockSocket, GuestPorts.Agent, limit.Token));
            await Task.Delay(200);
            var clock = Stopwatch.StartNew();
            var run = await vm.ShAsync(ExecUser.Agent, "echo through", TimeSpan.FromSeconds(30));
            Fact($"row S1: with {idle.Count} idle connections, a command ran in {clock.ElapsedMilliseconds} ms");
            run.Stdout.ShouldBe("through\n");
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3), "idle connections delayed a command");
        }
        finally
        {
            foreach (var s in idle) await s.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------------------------------------- the forwarder (S6)

    /// <summary>Root kills the forwarder; the agent starts it again, and 3128 is held by 10002 within 3 s.</summary>
    [Fact]
    public async Task a_killed_forwarder_is_started_again()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);
        const string Holder = ForwarderHolder + "echo end";
        string Holds(GuestRun r) => r.Stdout.Split('\n').FirstOrDefault(l => l.StartsWith("holder ", StringComparison.Ordinal)) ?? "";
        var before = "";
        for (var i = 0; i < 50 && before.Length == 0; i++) { before = Holds(await vm.ShAsync(ExecUser.Root, Holder)); if (before.Length == 0) await Task.Delay(100); }
        before.ShouldBe("holder 10002", "the precondition: the forwarder holds 3128");
        (await vm.ShAsync(ExecUser.Root, "pkill -9 -u 10002; sleep 0.1; " + Holder)).Stdout.ShouldNotContain("holder", Case.Sensitive, "the precondition: the kill took");
        var clock = Stopwatch.StartNew();
        var after = "";
        while (clock.Elapsed < TimeSpan.FromSeconds(3) && after.Length == 0)
        {
            after = Holds(await vm.ShAsync(ExecUser.Root, Holder));
            if (after.Length == 0) await Task.Delay(100);
        }
        Fact($"row S6: the forwarder held 3128 again {clock.ElapsedMilliseconds} ms after the kill ({after})");
        after.ShouldBe("holder 10002", "the forwarder was not started again within 3 s");
    }

    /// <summary>The image's own forwarder, in a process of the test's: another port and upstream, the listeners handed over as the agent hands them.</summary>
    private const string ForwarderHarness = """
        import atexit, importlib.util, os, signal, socket, sys, threading, time
        spec = importlib.util.spec_from_file_location("egress", "/usr/local/libexec/meshstead/egress.py")
        egress = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(egress)
        base = "/tmp/fwd-%d" % os.getpid()
        os.mkdir(base)
        egress.LISTEN_ADDRESS = ("127.0.0.1", 3999)
        egress.UPSTREAM_PATH = base + "/up.sock"
        accepted = []
        up = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        up.bind(egress.UPSTREAM_PATH)
        up.listen(128)
        def serve(c):
            while True:
                data = c.recv(4096)
                if not data:
                    break
                c.sendall(data)
            c.close()
        def accept():
            while True:
                c, _ = up.accept()
                accepted.append(1)
                threading.Thread(target=serve, args=(c,), daemon=True).start()
        threading.Thread(target=accept, daemon=True).start()
        def tcp_listener():
            s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            s.bind(egress.LISTEN_ADDRESS)
            s.listen(128)
            return s
        def unix_listener(listen=True, kind=socket.SOCK_STREAM):
            path = base + "/in-%d.sock" % time.monotonic_ns()
            s = socket.socket(socket.AF_UNIX, kind)
            s.bind(path)
            if listen:
                s.listen(128)
            return s, path
        def start(**variables):
            pid = os.fork()
            if pid == 0:
                for name in list(os.environ):
                    if name.startswith("MESHSTEAD_EGRESS"):
                        del os.environ[name]
                os.environ.update({k: str(v) for k, v in variables.items()})
                sys.stderr.flush()
                os._exit(egress.main())
            # A forwarder left running would hold this command's output open.
            atexit.register(end, pid)
            return pid
        def end(pid):
            try:
                os.kill(pid, signal.SIGKILL)
                os.waitpid(pid, 0)
            except OSError:
                pass
        def tcp():
            return socket.create_connection(egress.LISTEN_ADDRESS, timeout=10)
        def unix(path):
            s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            s.settimeout(10)
            s.connect(path)
            return s
        def echo(s, what=b"x"):
            try:
                s.sendall(what)
                return s.recv(len(what))
            except OSError:
                return b""

        """;

    /// <summary>
    /// Given a second listener (<c>MESHSTEAD_EGRESS_SOCKET_FD</c>), a Unix stream socket's, the forwarder relays its clients to the same
    /// upstream as the port's, and counts both in the same 64: the 65th is closed whichever it came by. Without the variable it serves the
    /// port alone, as it did.
    /// </summary>
    [Fact]
    public async Task the_forwarder_relays_a_handed_sockets_clients_and_counts_them_in_the_same_64()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);

        var run = await vm.PythonAsync(ExecUser.Agent, ForwarderHarness + """
            port, (sock, path) = tcp_listener(), unix_listener()
            start(MESHSTEAD_EGRESS_LISTEN_FD=port.fileno(), MESHSTEAD_EGRESS_SOCKET_FD=sock.fileno())
            held = [unix(path), tcp()]
            print("unix", echo(held[0], b"hello"))
            print("tcp", echo(held[1], b"there"))
            print("upstreams", len(accepted))
            while len(held) < 64:
                c = unix(path) if len(held) % 2 else tcp()
                assert echo(c) == b"x", len(held)
                held.append(c)
            print("65th unix", echo(unix(path)))
            print("65th tcp", echo(tcp()))
            print("held", echo(held[0]), echo(held[-1]), len(accepted))
            """, TimeSpan.FromSeconds(60));

        Fact($"forwarder socket: {run.Stdout.Replace('\n', '|')} {run.Stderr.Replace('\n', '|')}");
        run.Stdout.ShouldBe("unix b'hello'\ntcp b'there'\nupstreams 2\n65th unix b''\n65th tcp b''\nheld b'x' b'x' 64\n", run.Stderr);

        var without = await vm.PythonAsync(ExecUser.Agent, ForwarderHarness + """
            port = tcp_listener()
            start(MESHSTEAD_EGRESS_LISTEN_FD=port.fileno())
            print("tcp", echo(tcp(), b"there"))
            """, TimeSpan.FromSeconds(60));
        without.Stdout.ShouldBe("tcp b'there'\n", without.Stderr);
    }

    /// <summary>A descriptor that is not a listening Unix stream socket ends the forwarder with exit 1 and a sentence, and nothing is relayed.</summary>
    [Fact]
    public async Task a_handed_socket_that_is_not_a_listening_unix_stream_ends_the_forwarder()
    {
        kvm.RequireOrSkip();
        await using var vm = await AgentMachine.BootedAsync(kvm);

        var run = await vm.PythonAsync(ExecUser.Agent, ForwarderHarness + """
            port = tcp_listener()
            made = [unix_listener()[0], unix_listener(listen=False)[0], unix_listener(listen=False, kind=socket.SOCK_DGRAM)[0]]
            rows = {
                "listening unix stream": made[0].fileno(),
                "not listening": made[1].fileno(),
                "a datagram socket": made[2].fileno(),
                "a tcp listener": port.fileno(),
                "a file": os.open("/etc/hostname", os.O_RDONLY),
                "no descriptor": 250,
                "not a number": "x",
            }
            for name, fd in rows.items():
                pid = start(MESHSTEAD_EGRESS_LISTEN_FD=port.fileno(), MESHSTEAD_EGRESS_SOCKET_FD=fd)
                for _ in range(100):
                    done, status = os.waitpid(pid, os.WNOHANG)
                    if done:
                        break
                    time.sleep(0.02)
                print(name, "exit %d" % os.waitstatus_to_exitcode(status) if done else "running")
                if not done:
                    os.kill(pid, 9)
                    os.waitpid(pid, 0)
            """, TimeSpan.FromSeconds(60));

        Fact($"forwarder bad socket: {run.Stdout.Replace('\n', '|')} {run.Stderr.Replace('\n', '|')}");
        run.Stdout.ShouldBe(
            "listening unix stream running\nnot listening exit 1\na datagram socket exit 1\na tcp listener exit 1\na file exit 1\nno descriptor exit 1\nnot a number exit 1\n",
            run.Stderr);
        run.Stderr.ShouldContain("meshstead-egress: descriptor 250 is not a listening Unix socket");
    }
}
