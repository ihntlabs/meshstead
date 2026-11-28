using Meshstead.Sandbox.Abstractions;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// Containers in a microVM workspace (T12, plan 2026-11-27-containers-in-microvms): the overlay store for the agent's and root's
/// Podman, `docker` as Podman, and a compose stack run as written on the machine's own network, its traffic through the
/// machine's one way out (the forwarder, under the machine's key, to a stand-in for the core that dials the real hosts).
/// The guard's own policy and the network switch are the core's (EgressGateTests). Every row needs network (MESHSTEAD_TEST_NETWORK=1).
/// </summary>
[Collection("kvm")]
public sealed class VmContainersTests(KvmFixture kvm, ITestOutputHelper output)
{
    private const string NetworkSkip =
        "Behind the network switch: the core's stand-in dials the real hosts. Set MESHSTEAD_TEST_NETWORK=1 on a test host with network.";

    private const string Alpine = "docker.io/library/alpine:3.20";

    private void Fact(string text)
    {
        output.WriteLine(text);
        kvm.Record(text);
    }

    private void RequireNetwork()
    {
        kvm.RequireOrSkip();
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", NetworkSkip);
    }

    /// <summary>
    /// A person's machine: the overlay store for the agent and for root; a pull, a build whose RUN needs the network and changes and
    /// removes lower-layer files, built by the agent's Podman and by root's; a running container's own https request; a push that
    /// reaches the guard. Every connection under the machine's key.
    /// </summary>
    [Fact]
    public async Task a_person_machine_pulls_builds_and_runs_through_the_guard()
    {
        RequireNetwork();
        await using var core = new StubCore(dial: true);
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Person);

        var run = await rig.RunAsync(key, $$$"""
            echo "driver $(podman info --format '{{.Store.GraphDriverName}}')"
            echo "root-driver $(sudo podman info --format '{{.Store.GraphDriverName}}')"
            mkdir -p /workspace/img && cd /workspace/img
            printf 'FROM {{{Alpine}}}\nRUN apk add --no-cache jq\nRUN rm /etc/motd && echo changed > /etc/issue\nRUN jq --version > /v && test ! -e /etc/motd && grep -q changed /etc/issue\nRUN (unset http_proxy https_proxy HTTP_PROXY HTTPS_PROXY; wget -q -T 5 -O /dev/null http://1.1.1.1/ && echo build-direct-ok || echo build-direct-refused) > /direct\n' > Containerfile
            docker pull -q {{{Alpine}}} > /tmp/pull.out 2>&1; echo "pull $?"
            docker build -q -t localhost/t12 . > /tmp/build.out 2>&1; echo "build $?"
            sudo podman build -q -t localhost/t12 . > /tmp/rootbuild.out 2>&1; echo "rootbuild $?"
            docker run --rm localhost/t12 sh -c 'cat /v /direct; apk add -q --no-cache curl && curl -fsS -o /dev/null https://dl-cdn.alpinelinux.org/alpine/ && echo run-net-ok; curl -s --noproxy "*" -m 5 -o /dev/null http://1.1.1.1/ && echo run-direct-ok || echo run-direct-refused' > /tmp/run.out 2>&1; echo "run $?"
            cat /tmp/run.out
            docker push localhost/t12 push.test/t12 > /tmp/push.out 2>&1; echo "push $?"
            tail -n 3 /tmp/pull.out /tmp/build.out /tmp/rootbuild.out /tmp/push.out
            """, seconds: 600);

        var hosts = core.Preambles.Select(p => p.Host).Distinct().Order().ToList();
        Fact($"person: {run.Stdout.Replace('\n', '|')}; hosts {string.Join(',', hosts)}");
        Parse.After(run.Stdout, "driver").ShouldBe("overlay", run.Stdout);
        Parse.After(run.Stdout, "root-driver").ShouldBe("overlay", run.Stdout);
        foreach (var step in new[] { "pull", "build", "rootbuild", "run" })
            Parse.After(run.Stdout, step).ShouldBe("0", run.Stdout);
        run.Stdout.ShouldContain("jq-", Case.Sensitive, run.Stdout);
        run.Stdout.ShouldContain("run-net-ok", Case.Sensitive, run.Stdout);
        run.Stdout.ShouldContain("build-direct-refused", Case.Sensitive, run.Stdout);
        run.Stdout.ShouldContain("run-direct-refused", Case.Sensitive, run.Stdout);
        Parse.After(run.Stdout, "push").ShouldNotBe("0", run.Stdout);
        hosts.ShouldContain("registry-1.docker.io");
        hosts.ShouldContain("dl-cdn.alpinelinux.org");
        hosts.ShouldContain("push.test", "the push did not reach the guard");
        core.Preambles.Select(p => p.Key).Distinct().ToList().ShouldBe([key], "a connection reached the core under another key");
    }

    /// <summary>A shared room's machine with room root on (the default): a pull and a run.</summary>
    [Fact]
    public async Task a_room_machine_with_root_runs_containers()
    {
        RequireNetwork();
        await using var core = new StubCore(dial: true);
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Room);

        var run = await rig.RunAsync(key, $"docker pull -q {Alpine} > /tmp/pull.out 2>&1; echo \"pull $?\"; docker run --rm {Alpine} echo room-ok; tail -n 3 /tmp/pull.out", seconds: 300);

        Fact($"room: {run.Stdout.Replace('\n', '|')}");
        Parse.After(run.Stdout, "pull").ShouldBe("0", run.Stdout);
        run.Stdout.ShouldContain("room-ok", Case.Sensitive, run.Stdout);
        core.Preambles.Select(p => p.Key).Distinct().ToList().ShouldBe([key]);
    }

    /// <summary>
    /// A compose project as people write them, run unchanged from its parent folder with two -f files: a network with an alias, a
    /// published port, container_name and hostname, a health-gated dependency, an env_file, a build with a context, and a service
    /// from another file by extends. Every name reaches its service on the machine's localhost; no pod is made, even when asked;
    /// a detached service is running and keeps the machine awake, and down removes it.
    /// </summary>
    [Fact]
    public async Task a_compose_stack_runs_as_written()
    {
        RequireNetwork();
        await using var core = new StubCore(dial: true);
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Person);
        const string files = "-f sub/compose.yaml -f sub/compose.extra.yaml -p t12";

        var run = await rig.RunAsync(key, $$$"""
            mkdir -p /workspace/proj/sub/web && cd /workspace/proj/sub
            cat > compose.yaml <<'YAML'
            networks: {backend: {}}
            services:
              db:
                image: {{{Alpine}}}
                container_name: pg
                hostname: dbhost
                networks: {backend: {aliases: [database]}}
                ports: ["5432:5432"]
                command: sh -c 'sleep 8; while true; do printf "HTTP/1.0 200 OK\r\n\r\nhi-db" | nc -l -p 5432; done'
                healthcheck: {test: ["CMD-SHELL", "wget -Y off -q -O /dev/null http://127.0.0.1:5432/"], interval: 1s, retries: 30}
              web:
                build: {context: ./web}
                depends_on: {db: {condition: service_healthy}, cache: {condition: service_started}}
                networks: [backend]
                env_file: ./web.env
                command: sh -c 'fail=0; for h in db pg dbhost database; do a=; for i in 1 2 3 4 5 6; do a=$$(wget -Y off -q -O- http://$$h:5432/) && break; sleep 0.3; done; echo "name $$h $$a"; [ "$$a" = hi-db ] || fail=1; done; wget -Y off -q -O- http://cachebox:6379/; echo; echo "greeting $$GREETING"; echo "np $$NO_PROXY"; for i in 1 2 3 4 5 6; do b=$$(curl -s -m 5 http://db:5432/) && break; sleep 0.3; done; echo "viaenv $$b"; exit $$fail'
            YAML
            cat > compose.extra.yaml <<'YAML'
            services:
              cache:
                extends: {file: base.yaml, service: base}
            YAML
            cat > base.yaml <<'YAML'
            services:
              base:
                image: {{{Alpine}}}
                container_name: cachebox
                command: sh -c 'while true; do printf "HTTP/1.0 200 OK\r\n\r\nhi-cache" | nc -l -p 6379; done'
            YAML
            printf 'GREETING=hi\nNO_PROXY=corp.example\n' > web.env
            printf 'FROM {{{Alpine}}}\nRUN apk add --no-cache curl\n' > web/Containerfile
            cd /workspace/proj
            echo "which $(command -v podman-compose) $(command -v docker-compose)"
            timeout 400 docker compose {{{files}}} up --abort-on-container-exit --exit-code-from web > /tmp/up.out 2>&1; echo "up $?"
            podman ps -a --format '{{.Names}} {{.Status}}' | sed 's/^/state /'
            grep -c 'name [a-z]* hi-db' /tmp/up.out | sed 's/^/db-answers /'; grep -o 'name [a-z]* [a-z-]*' /tmp/up.out; grep -c 'hi-cache' /tmp/up.out | sed 's/^/cache-answers /'
            grep -o 'greeting [a-z]*' /tmp/up.out | head -1
            grep -o 'np [^ ]*' /tmp/up.out | head -1
            grep -o 'viaenv [a-z-]*' /tmp/up.out | head -1
            docker compose {{{files}}} run --rm --no-deps cache grep -c -f etc/hostname etc/hostname > /tmp/ls.out 2>&1; echo "app-f $?"; tail -n 2 /tmp/ls.out | sed 's/^/app-f-out /'
            timeout 60 docker compose {{{files}}} down > /dev/null 2>&1
            timeout 120 docker compose {{{files}}} up -d > /tmp/detached.out 2>&1; echo "detached $?"
            for i in $(seq 1 60); do [ "$(podman inspect t12_web_1 --format '{{.State.Status}}')" = exited ] && break; sleep 0.5; done
            echo "detached-web $(podman inspect t12_web_1 --format '{{.State.ExitCode}}')"
            timeout 60 docker compose {{{files}}} down > /dev/null 2>&1
            timeout 120 docker compose --in-pod=true {{{files}}} up -d db > /tmp/upd.out 2>&1; echo "upd $?"
            echo "pods [$(podman pod ps -q)]"
            echo "running [$(podman ps --filter status=running --format '{{.Names}}')]"
            tail -n 20 /tmp/up.out
            """, seconds: 600);
        var busyUp = (await rig.RootAsync("/usr/local/libexec/meshstead/guest-busy")).Trim();
        var down = await rig.RunAsync(key, $"cd /workspace/proj && timeout 60 docker compose {files} down > /tmp/down.out 2>&1; echo \"down $?\"; echo \"left [$(podman ps -aq)]\"", seconds: 120);
        var busyDown = (await rig.RootAsync("""
            for i in $(seq 1 150); do n=$(/usr/local/libexec/meshstead/guest-busy); [ "$n" = 0 ] && break; sleep 0.2; done; echo $n
            [ "$n" = 0 ] || for f in $(find /sys/fs/cgroup/work -name cgroup.procs); do while read -r p; do echo "left-process $(tr '\0' ' ' < /proc/$p/cmdline)"; done < "$f"; done
            """)).Trim();
        var rootful = await rig.RunAsync(key, $"sudo podman run -d --rm {Alpine} sleep 300 > /dev/null; echo started", seconds: 60);
        var busyRoot = (await rig.RootAsync("/usr/local/libexec/meshstead/guest-busy")).Trim();
        await rig.RunAsync(key, "sudo podman rm -af -t 0 > /dev/null 2>&1", seconds: 60);

        Fact($"compose: {run.Stdout.Replace('\n', '|')}; busy up {busyUp}, down {busyDown}, rootful {busyRoot}; {down.Stdout.Replace('\n', '|')}");
        run.Stdout.ShouldContain("which /usr/bin/podman-compose /usr/bin/docker-compose", Case.Sensitive, run.Stdout);
        Parse.After(run.Stdout, "up").ShouldBe("0", run.Stdout);
        Parse.After(run.Stdout, "db-answers").ShouldBe("4", run.Stdout);
        Parse.After(run.Stdout, "cache-answers").ShouldBe("1", run.Stdout);
        Parse.After(run.Stdout, "greeting").ShouldBe("hi", run.Stdout);
        Parse.After(run.Stdout, "np").ShouldStartWith("corp.example,", customMessage: run.Stdout);
        Parse.After(run.Stdout, "np").Split(',').ShouldContain("db", run.Stdout);
        run.Stdout.ShouldContain("viaenv hi-db", Case.Sensitive, run.Stdout);
        Parse.After(run.Stdout, "app-f").ShouldBe("0", run.Stdout);
        Parse.After(run.Stdout, "detached").ShouldBe("0", run.Stdout);
        Parse.After(run.Stdout, "detached-web").ShouldBe("0", "detached up started web before db was healthy: " + run.Stdout);
        Parse.After(run.Stdout, "upd").ShouldBe("0", run.Stdout);
        run.Stdout.ShouldContain("pods []", Case.Sensitive, run.Stdout);
        run.Stdout.ShouldContain("running [pg]", Case.Sensitive, run.Stdout);
        int.Parse(busyUp, System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThan(0, "a running service must keep the machine awake");
        Parse.After(down.Stdout, "down").ShouldBe("0", down.Stdout);
        down.Stdout.ShouldContain("left []", Case.Sensitive, down.Stdout);
        busyDown.Split('\n')[0].ShouldBe("0", "after down the machine may sleep: " + busyDown);
        rootful.Stdout.ShouldContain("started");
        int.Parse(busyRoot, System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThan(0, "a rootful container must keep the machine awake");
    }

    /// <summary>A registry the guard refuses: the pull fails, and nothing else was reached.</summary>
    [Fact]
    public async Task a_refused_registry_is_refused()
    {
        RequireNetwork();
        await using var core = new StubCore(dial: true, refuse: ["registry-1.docker.io"]);
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = core.Address);
        var key = VmRig.NewKey(MachineKind.Person);

        var run = await rig.RunAsync(key, $"docker pull -q {Alpine} > /tmp/pull.out 2>&1; echo \"pull $?\"; tail -n 2 /tmp/pull.out", seconds: 120);

        Fact($"refused: {run.Stdout.Replace('\n', '|')}");
        Parse.After(run.Stdout, "pull").ShouldNotBe("0", run.Stdout);
        core.Preambles.Select(p => p.Host).Distinct().ToList().ShouldBe(["registry-1.docker.io"]);
    }
}
