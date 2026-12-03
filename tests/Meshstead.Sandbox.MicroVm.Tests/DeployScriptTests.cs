using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Meshstead.GuestProtocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// <c>deploy/setup.sh</c> and <c>deploy/vm/build-images.sh</c>, run in a scratch copy of
/// <c>deploy/</c> with a fake <c>.env</c>, a stand-in for <c>/dev/kvm</c> (the script's <c>MESHSTEAD_KVM_DEVICE</c>: <c>/dev/tty</c>, a
/// character device of a group that is not root's) and stand-ins for <c>id</c>, <c>hostname</c>, <c>openssl</c>, <c>ss</c>,
/// <c>setpriv</c>, <c>chown</c>, <c>podman</c>, <c>docker</c> and <c>keys.sh</c> that only write down what they were asked (the
/// queries, <c>docker info</c> and the like, are not written down): never a live deployment, never its <c>.env</c>, never Docker.
/// The stand-in <c>id</c> says this is root, run through sudo by uid <see cref="Installer"/>.
/// </summary>
public sealed class DeployScriptTests : IDisposable
{
    private static readonly string Repo = KvmFixture.RepoRoot();
    /// <summary>The stand-in for the user who ran sudo (<c>SUDO_UID</c> and <c>SUDO_GID</c>).</summary>
    private const string Installer = "54321";
    /// <summary>A character device whose group is not root's: <c>/dev/kvm</c>'s stand-in.</summary>
    private const string Kvm = "/dev/tty";
    private static readonly UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        foreach (var folder in _folders.Where(Directory.Exists)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>A scratch repository: <c>deploy/</c> with the scripts under test copied, the others stood in, and stand-ins on a PATH of their own.</summary>
    private sealed class Scratch
    {
        public required string Root { get; init; }
        public string Deploy => Path.Combine(Root, "deploy");
        public string Env => Path.Combine(Deploy, ".env");
        /// <summary>The sandbox's folder when <c>.env</c> names none (the script's <c>MESHSTEAD_SETUP_SANDBOX_DIR</c>).</summary>
        public string Sandbox => Path.Combine(Root, "sandbox");
        public string Keys => Path.Combine(Root, "keys");
        public string Bin => Path.Combine(Root, "bin");
        public string Tmp => Path.Combine(Root, "tmp");
        public string Calls => Path.Combine(Root, "calls.log");
        /// <summary>The folder each stand-in <c>podman</c> was run from, one line per call.</summary>
        public string Cwds => Calls + ".cwd";
        public IReadOnlyList<string> CallLines => File.Exists(Calls) ? File.ReadAllLines(Calls) : [];
        /// <summary>Lines the stand-in <c>ss -Hltn</c> prints.</summary>
        public void Listening(params int[] ports) =>
            File.WriteAllLines(Calls + ".ss", ports.Select(p => $"LISTEN 0      4096         0.0.0.0:{p}      0.0.0.0:*"));
        /// <summary>A user number the stand-in <c>id -nu</c> knows, and its account.</summary>
        public void Account(string uid, string name) => File.AppendAllText(Calls + ".accounts", $"{uid} {name}\n");
    }

    private static void Put(string path, string text, bool executable = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (executable) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The <c>.env</c> of an install whose sandbox number is this account's own, so the folders it makes are that number's.</summary>
    private static string OwnEnv(Scratch s, string extra = "") =>
        $"MESHSTEAD_SANDBOX_UID={Id("-u")}\nMESHSTEAD_SANDBOX_GID={Id("-g")}\nMESHSTEAD_SANDBOX_DIR={s.Sandbox}\nMeshstead__PublicUrl=https://m.example.org\n{extra}";

    /// <summary>A scratch; <paramref name="env"/> null leaves <c>deploy/.env</c> out (setup makes it from <c>.env.example</c>).</summary>
    private Scratch NewScratch(Func<Scratch, string>? env = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "msdeploy-" + Guid.NewGuid().ToString("N")[..10]);
        _folders.Add(root);
        var s = new Scratch { Root = root };
        Directory.CreateDirectory(s.Tmp);
        // The scripts under test, as they are in the repository.
        foreach (var script in new[] { "setup.sh", "env-file.sh", "vm/setup.sh", "vm/build-images.sh" }.Where(f => File.Exists(Path.Combine(Repo, "deploy", f))))
        {
            Put(Path.Combine(s.Deploy, script), File.ReadAllText(Path.Combine(Repo, "deploy", script)), executable: true);
        }
        Put(Path.Combine(s.Deploy, ".env.example"), File.ReadAllText(Path.Combine(Repo, "deploy", ".env.example")));
        if (env is not null) Put(s.Env, env(s));
        // Stand-ins: each writes down its command line. docker and podman answer an image's id, labels and environment (build-images.sh
        // writes root.json from them); docker's queries answer as Docker 29 with Compose v2, unless <calls>.no-docker exists, and
        // `ps` prints <calls>.ps. `podman --url <socket> info` answers for the sockets named by <calls>.podman-sock and <calls>.docker-sock.
        const string Engine = """
            #!/bin/bash
            name=$(basename "$0")
            case "$*" in
              info) [ ! -e "$CALLS.no-docker" ]; exit ;;
              --version) [ "$name" = docker ] && echo 'Docker version 29.1.3, build f52814d' || echo 'podman version 5.4.2'; exit 0 ;;
              'compose version') echo 'Docker Compose version v2.40.3'; exit 0 ;;
              ps\ *) cat "$CALLS.ps" 2>/dev/null; exit 0 ;;
              *'--url unix:///run/podman/podman.sock info'*) [ -e "$CALLS.podman-sock" ]; exit ;;
              *'--url unix:///var/run/docker.sock info'*) [ -e "$CALLS.docker-sock" ]; exit ;;
            esac
            echo "$name $*" >> "$CALLS"
            [ "$name" = podman ] && pwd >> "$CALLS.cwd"
            case "$*" in
              run\ *) [ ! -e "$CALLS.fail-run" ] || exit 1 ;;
            esac
            case "$*" in
              *'{{.Size}}'*) echo "${FAKE_IMAGE_SIZE:-1000}" ;;
              *'{{.Id}}'*) echo sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa ;;
              *Labels*) echo '{}' ;;
              *Env*) echo '[]' ;;
            esac
            exit 0
            """;
        Put(Path.Combine(s.Bin, "docker"), Engine + "\n", executable: true);
        Put(Path.Combine(s.Bin, "podman"), Engine + "\n", executable: true);
        // sudo runs the command as the caller (after `-u <user>`); setpriv runs it as the caller too; chown only writes down (the tests are not root).
        Put(Path.Combine(s.Bin, "sudo"), "#!/bin/bash\necho \"sudo $*\" >> \"$CALLS\"\nshift 2\nexec /usr/bin/env \"$@\"\n", executable: true);
        Put(Path.Combine(s.Bin, "setpriv"), "#!/bin/bash\necho \"setpriv $*\" >> \"$CALLS\"\nwhile [[ $1 == --* ]]; do shift; done\nexec \"$@\"\n", executable: true);
        Put(Path.Combine(s.Bin, "chown"), "#!/bin/bash\necho \"chown $*\" >> \"$CALLS\"\n", executable: true);
        // id: root through sudo (FAKE_EUID says otherwise), and the accounts in <calls>.accounts; anything else is the real id.
        Put(Path.Combine(s.Bin, "id"), """
            #!/bin/bash
            case "$1" in
              -u) [ $# = 1 ] && { echo "${FAKE_EUID:-0}"; exit 0; } ;;
              -nu) name=$(awk -v u="$2" '$1 == u { print $2 }' "$CALLS.accounts" 2>/dev/null); [ -n "$name" ] && { echo "$name"; exit 0; }
                   echo "id: '$2': no such user" >&2; exit 1 ;;
            esac
            exec /usr/bin/id "$@"
            """ + "\n", executable: true);
        // hostname -I: <calls>.hostname when it exists, else three IPv4 addresses.
        Put(Path.Combine(s.Bin, "hostname"), "#!/bin/bash\n[ \"$1\" = -I ] || exit 0\n[ -e \"$CALLS.hostname\" ] && exec cat \"$CALLS.hostname\"\necho '192.0.2.5 198.51.100.7 172.17.0.1 '\n", executable: true);
        Put(Path.Combine(s.Bin, "openssl"), "#!/bin/bash\n[ \"$*\" = 'rand -hex 32' ] && od -An -tx1 -N32 /dev/urandom | tr -d ' \\n' && echo\n", executable: true);
        Put(Path.Combine(s.Bin, "ss"), "#!/bin/bash\ncat \"$CALLS.ss\" 2>/dev/null\nexit 0\n", executable: true);
        // keys.sh: writes down its command and makes the key file, as the real one does.
        Put(Path.Combine(s.Deploy, "keys.sh"), "#!/bin/bash\necho \"keys.sh $*\" >> \"$CALLS\"\nmkdir -p \"$MESHSTEAD_KEY_DIR\" && : > \"$MESHSTEAD_KEY_DIR/kek\"\n", executable: true);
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

    private static Dictionary<string, string> ScriptEnv(Scratch s) => new()
    {
        ["PATH"] = s.Bin + ":/usr/bin:/bin",
        ["CALLS"] = s.Calls,
        ["MESHSTEAD_KVM_DEVICE"] = Kvm,
        // The refusal of other architectures is its own row; the rest stand on an x86_64 host whatever this one is.
        ["MESHSTEAD_SETUP_ARCH"] = "x86_64",
        ["MESHSTEAD_SETUP_SANDBOX_DIR"] = s.Sandbox,
        ["MESHSTEAD_KEY_DIR"] = s.Keys,
        // build-images.sh's work folders, and every mktemp's, in the scratch.
        ["MESHSTEAD_BUILD_TMP"] = s.Tmp,
        ["TMPDIR"] = s.Tmp,
        ["SUDO_UID"] = Installer,
        ["SUDO_GID"] = Installer,
    };

    private static Task<Run.Outcome> RunAsync(Scratch s, string script, params string[] args) =>
        Run.Async("/bin/bash", [Path.Combine(s.Deploy, script), .. args], TimeSpan.FromSeconds(60), ScriptEnv(s));

    /// <summary><c>setup.sh</c> with <paramref name="args"/>, and the environment changed by <paramref name="change"/>.</summary>
    private static Task<Run.Outcome> SetupAsync(Scratch s, string[] args, Action<Dictionary<string, string>>? change = null)
    {
        var env = ScriptEnv(s);
        change?.Invoke(env);
        return Run.Async("/bin/bash", [Path.Combine(s.Deploy, "setup.sh"), .. args], TimeSpan.FromSeconds(60), env);
    }

    private static readonly string[] NoBuild = ["--no-build"];

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string? Value(Scratch s, string key) =>
        File.ReadAllLines(s.Env).Where(l => l.StartsWith(key + "=", StringComparison.Ordinal)).Select(l => l[(key.Length + 1)..]).LastOrDefault();

    /// <summary>The control the KVM rows stand on: the stand-in device has a group that is not root's.</summary>
    private static uint KvmGid()
    {
        var gid = HostStat.Of(Kvm)!.Value.Gid;
        Assert.SkipWhen(gid == 0, Kvm + "'s group is 0 here, so it cannot stand in for /dev/kvm.");
        return gid;
    }

    // ---- setup.sh -----------------------------------------------------------------------------------------------

    /// <summary>
    /// A first run makes <c>.env</c> from <c>.env.example</c> and writes every value: three different random secrets, the sandbox's
    /// folder and number, the host's addresses, the URL, the engine and, with KVM, the microVM values. <c>.env</c> is 0600 and given to
    /// the user who ran sudo; no secret is printed.
    /// </summary>
    [Fact]
    public async Task a_first_run_writes_every_value()
    {
        var s = NewScratch();
        var gid = KvmGid();

        var run = await SetupAsync(s, ["--url", "https://m.example.org", "--no-build"]);

        run.ShouldSucceed("first run");
        var secrets = new[] { "POSTGRES_PASSWORD", "MESHSTEAD_SANDBOX_TOKEN", "MESHSTEAD_EGRESS_TOKEN" }.Select(k => Value(s, k)).ToList();
        foreach (var secret in secrets)
        {
            secret.ShouldNotBeNull();
            secret.ShouldMatch("^[0-9a-f]{64}$");
            (run.Stdout + run.Stderr).ShouldNotContain(secret!, Case.Sensitive, "a secret was printed");
        }
        secrets.Distinct().Count().ShouldBe(3);
        Value(s, "MESHSTEAD_SANDBOX_DIR").ShouldBe(s.Sandbox);
        Value(s, "MESHSTEAD_SANDBOX_UID").ShouldBe("10002");
        Value(s, "MESHSTEAD_SANDBOX_GID").ShouldBe("10002");
        Value(s, "MESHSTEAD_HOST_ADDRESSES").ShouldBe("192.0.2.5,198.51.100.7,172.17.0.1");
        Value(s, "Meshstead__PublicUrl").ShouldBe("https://m.example.org");
        Value(s, "MESHSTEAD_ENGINE").ShouldBe("docker");
        Value(s, "MESHSTEAD_KVM_GID").ShouldBe(gid.ToString(CultureInfo.InvariantCulture));
        var memory = int.Parse(Value(s, "MESHSTEAD_SANDBOX_MEMORY_MB")!, CultureInfo.InvariantCulture);
        (memory > 0 && memory % 1024 == 0).ShouldBeTrue($"the machines' memory is whole GB: {memory}");
        int.Parse(Value(s, "MESHSTEAD_SANDBOX_CPUS")!, CultureInfo.InvariantCulture).ShouldBeGreaterThanOrEqualTo(1);
        Value(s, "MESHSTEAD_SANDBOX_LIMIT_MB").ShouldBe((memory + 512).ToString(CultureInfo.InvariantCulture));
        Value(s, "COMPOSE_FILE").ShouldBe("compose.yaml:compose.microvm.yaml");
        File.GetUnixFileMode(s.Env).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.GetUnixFileMode(s.Deploy).ShouldBe(Mode0700);
        s.CallLines.ShouldContain($"chown {Installer}:{Installer} {s.Env}");
    }

    /// <summary>A second run leaves <c>.env</c> byte for byte as the first left it, does not even rewrite it, and says so.</summary>
    [Fact]
    public async Task a_second_run_leaves_env_as_the_first_left_it()
    {
        var s = NewScratch(s => OwnEnv(s, "MESHSTEAD_DB_PASSWORD=keep-me\n"));
        KvmGid();
        (await SetupAsync(s, NoBuild)).ShouldSucceed("first run");
        Value(s, "MESHSTEAD_DB_PASSWORD").ShouldBe("keep-me", "a line that is not setup.sh's was changed");
        var bytes = Sha(s.Env);
        var written = File.GetLastWriteTimeUtc(s.Env);
        await Task.Delay(1100, TestContext.Current.CancellationToken);

        var second = await SetupAsync(s, NoBuild);

        second.ShouldSucceed("second run");
        Sha(s.Env).ShouldBe(bytes, ".env changed on a second run");
        File.GetLastWriteTimeUtc(s.Env).ShouldBe(written, ".env was rewritten by a second run");
        second.Stdout.ShouldContain("already as it should be");
    }

    /// <summary>Review Focus 1: a re-run with the first run's flags, after the operator edited the memory and the URL, keeps both edits.</summary>
    [Fact]
    public async Task an_edited_value_is_kept()
    {
        var s = NewScratch(s => OwnEnv(s).Replace("Meshstead__PublicUrl=https://m.example.org\n", "", StringComparison.Ordinal));
        KvmGid();
        (await SetupAsync(s, ["--url", "https://a.example.org", "--no-build"])).ShouldSucceed("first run");
        var text = File.ReadAllText(s.Env).Replace("Meshstead__PublicUrl=https://a.example.org", "Meshstead__PublicUrl=https://b.example.org", StringComparison.Ordinal);
        text = System.Text.RegularExpressions.Regex.Replace(text, "(?m)^MESHSTEAD_SANDBOX_MEMORY_MB=.*$", "MESHSTEAD_SANDBOX_MEMORY_MB=3072");
        File.WriteAllText(s.Env, text);
        var edited = Sha(s.Env);

        var run = await SetupAsync(s, ["--url", "https://a.example.org", "--no-build"]);

        run.ShouldSucceed("re-run");
        Sha(s.Env).ShouldBe(edited);
        Value(s, "Meshstead__PublicUrl").ShouldBe("https://b.example.org");
        Value(s, "MESHSTEAD_SANDBOX_MEMORY_MB").ShouldBe("3072");
        run.Stdout.ShouldContain("already as it should be");
    }

    /// <summary>
    /// <c>.env</c> is read as Compose reads it: an <c>export KEY=value</c> line and a value with a <c># comment</c> are set values, so a run
    /// keeps both lines as they were and adds no second password (Compose would take it, and the core would lose its database).
    /// </summary>
    [Fact]
    public async Task values_written_as_compose_reads_them_are_kept()
    {
        var s = NewScratch(s => OwnEnv(s, "export POSTGRES_PASSWORD=old-password\nMESHSTEAD_SANDBOX_MEMORY_MB=3072 # mine\n"));
        KvmGid();

        (await SetupAsync(s, NoBuild)).ShouldSucceed("run");

        var lines = File.ReadAllLines(s.Env);
        lines.ShouldContain("export POSTGRES_PASSWORD=old-password");
        lines.ShouldContain("MESHSTEAD_SANDBOX_MEMORY_MB=3072 # mine");
        lines.Count(l => l.Contains("POSTGRES_PASSWORD", StringComparison.Ordinal)).ShouldBe(1, "a second password was added");
        lines.Count(l => l.Contains("MESHSTEAD_SANDBOX_MEMORY_MB", StringComparison.Ordinal)).ShouldBe(1);
    }

    /// <summary>
    /// <c>hostname -I</c>'s addresses are written only where the core accepts them: IPv4, and IPv6 that is global (not 6to4 or Teredo)
    /// or unique-local. A site-local <c>fec0::</c> (QEMU's user network) or a link-local <c>fe80::</c> would stop the core at boot, so they
    /// are left out, and the output names them.
    /// </summary>
    [Fact]
    public async Task host_addresses_the_core_would_refuse_are_left_out()
    {
        var s = NewScratch(s => OwnEnv(s));
        File.WriteAllText(s.Calls + ".hostname", "10.0.2.15 172.17.0.1 fec0::5054:ff:fe12:3456 fd00::5 2001:db8::7 fe80::1 \n");

        var run = await SetupAsync(s, NoBuild);

        run.ShouldSucceed("run");
        Value(s, "MESHSTEAD_HOST_ADDRESSES").ShouldBe("10.0.2.15,172.17.0.1,fd00::5,2001:db8::7");
        run.Stdout.ShouldContain("fec0::5054:ff:fe12:3456");
        run.Stdout.ShouldContain("fe80::1");
    }

    /// <summary>
    /// A URL already set is kept when <c>--domain</c> or <c>--url</c> implies another (never replaced), and setup says so in one line naming
    /// both and how to change it: a kept <c>http://localhost:8780</c> on a domain install would leave passkeys broken, silently.
    /// </summary>
    [Theory]
    [InlineData("--domain", "m.example.org", "https://m.example.org")]
    [InlineData("--url", "https://n.example.org", "https://n.example.org")]
    public async Task a_kept_url_that_a_flag_differs_from_is_named(string flag, string value, string implied)
    {
        var s = NewScratch(s => OwnEnv(s).Replace("Meshstead__PublicUrl=https://m.example.org", "Meshstead__PublicUrl=http://localhost:8780", StringComparison.Ordinal));

        var run = await SetupAsync(s, [flag, value, "--no-build"]);

        run.ShouldSucceed("run");
        Value(s, "Meshstead__PublicUrl").ShouldBe("http://localhost:8780");
        var line = run.Stdout.Split('\n').Where(l => l.Contains("Meshstead__PublicUrl", StringComparison.Ordinal) && l.Contains("http://localhost:8780", StringComparison.Ordinal)).ToList().ShouldHaveSingleItem(run.Stdout);
        line.ShouldContain(implied);
        line.ShouldContain("edit");
        line.ShouldContain("run setup again");
    }

    /// <summary>An operator's own <c>MESHSTEAD_SANDBOX_LIMIT_MB</c> survives a run: it is written only when unset.</summary>
    [Fact]
    public async Task an_edited_limit_is_kept()
    {
        var s = NewScratch(s => OwnEnv(s, "MESHSTEAD_SANDBOX_LIMIT_MB=9999\n"));
        KvmGid();

        (await SetupAsync(s, NoBuild)).ShouldSucceed("run");

        Value(s, "MESHSTEAD_SANDBOX_LIMIT_MB").ShouldBe("9999");
    }

    /// <summary>A memory setting with a leading zero is a decimal number: <c>08</c> is 8, not an octal error, and the limit is 8 + 512.</summary>
    [Fact]
    public async Task a_memory_with_a_leading_zero_is_read_as_decimal()
    {
        var s = NewScratch(s => OwnEnv(s, "MESHSTEAD_SANDBOX_MEMORY_MB=08\n"));
        KvmGid();

        (await SetupAsync(s, NoBuild)).ShouldSucceed("run");

        Value(s, "MESHSTEAD_SANDBOX_LIMIT_MB").ShouldBe("520");
    }

    /// <summary>
    /// Review Focus 2 (APPSVR2): <c>MESHSTEAD_EGRESS_DIR</c> set and no <c>MESHSTEAD_SANDBOX_DIR</c>. Setup names that folder as the sandbox's,
    /// keeps the number already set, and moves nothing: what is in the folder stays, and the default folder is not made.
    /// </summary>
    [Fact]
    public async Task an_install_with_the_old_egress_folder_keeps_it()
    {
        var egress = "";
        var s = NewScratch(s =>
        {
            egress = Path.Combine(s.Root, "egress");
            return OwnEnv(s).Replace($"MESHSTEAD_SANDBOX_DIR={s.Sandbox}\n", $"MESHSTEAD_EGRESS_DIR={egress}\n", StringComparison.Ordinal);
        });
        KvmGid();
        Directory.CreateDirectory(Path.Combine(egress, "vm", "shared"), Mode0700);
        Put(Path.Combine(egress, "vm", "shared", "root.img"), "the old root image");

        (await SetupAsync(s, NoBuild)).ShouldSucceed("run");

        Value(s, "MESHSTEAD_SANDBOX_DIR").ShouldBe(egress);
        Value(s, "MESHSTEAD_SANDBOX_UID").ShouldBe(Id("-u"));
        Value(s, "MESHSTEAD_SANDBOX_GID").ShouldBe(Id("-g"));
        Value(s, "MESHSTEAD_EGRESS_DIR").ShouldBe(egress);
        File.ReadAllText(Path.Combine(egress, "vm", "shared", "root.img")).ShouldBe("the old root image");
        Directory.Exists(s.Sandbox).ShouldBeFalse("the default folder was made");
    }

    /// <summary>
    /// Review Focus 3: user number 10002 already has an account here, and <c>.env</c> names no number: setup stops with a sentence naming
    /// the account and <c>MESHSTEAD_SANDBOX_UID</c>, and writes nothing. With the number set in <c>.env</c>, it goes on.
    /// </summary>
    [Fact]
    public async Task a_taken_user_number_stops_setup_unless_it_was_set()
    {
        var s = NewScratch(s => $"Meshstead__PublicUrl=https://m.example.org\nMESHSTEAD_SANDBOX_DIR={s.Sandbox}\n");
        KvmGid();
        s.Account("10002", "someone");
        var before = Sha(s.Env);

        var run = await SetupAsync(s, NoBuild);

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain("10002");
        run.Stderr.ShouldContain("someone");
        run.Stderr.ShouldContain("MESHSTEAD_SANDBOX_UID");
        Sha(s.Env).ShouldBe(before);
        Directory.Exists(s.Sandbox).ShouldBeFalse();

        File.AppendAllText(s.Env, "MESHSTEAD_SANDBOX_UID=10002\nMESHSTEAD_SANDBOX_GID=10002\n");
        (await SetupAsync(s, NoBuild)).ShouldSucceed("with the number set");
    }

    /// <summary>UID or GID 0, or the installer's own number, is refused, set in <c>.env</c> or not.</summary>
    [Theory]
    [InlineData("MESHSTEAD_SANDBOX_UID=0\n", null)]
    [InlineData("MESHSTEAD_SANDBOX_GID=0\n", null)]
    [InlineData("MESHSTEAD_SANDBOX_UID=" + Installer + "\n", null)]
    [InlineData("", "10002")]
    public async Task uid_zero_or_the_installers_own_is_refused(string set, string? installer)
    {
        var s = NewScratch(s => $"Meshstead__PublicUrl=https://m.example.org\nMESHSTEAD_SANDBOX_DIR={s.Sandbox}\n{set}");
        var before = Sha(s.Env);

        var run = await SetupAsync(s, NoBuild, env => { if (installer is not null) env["SUDO_UID"] = env["SUDO_GID"] = installer; });

        run.Exit.ShouldNotBe(0, "setup went on with " + (set == "" ? "the default number, the installer's own" : set));
        run.Stderr.ShouldContain("root's or yours");
        Sha(s.Env).ShouldBe(before);
        s.CallLines.ShouldBeEmpty();
    }

    /// <summary>Review Focus 4: with <c>--domain</c>, a port Caddy needs that is in use stops setup, naming it, before <c>.env</c> is made.</summary>
    [Theory]
    [InlineData(80)]
    [InlineData(443)]
    public async Task a_domain_with_a_busy_port_stops_before_anything_is_written(int port)
    {
        var s = NewScratch();
        s.Listening(port);

        var run = await SetupAsync(s, ["--domain", "m.example.org", "--no-build"]);

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain($"port {port}");
        File.Exists(s.Env).ShouldBeFalse(".env was written");
        Directory.Exists(s.Sandbox).ShouldBeFalse();
        s.CallLines.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_domain_adds_the_https_file_its_url_and_caddy_as_the_known_proxy()
    {
        var s = NewScratch();

        (await SetupAsync(s, ["--domain", "m.example.org", "--no-build"])).ShouldSucceed("run");

        Value(s, "COMPOSE_FILE")!.ShouldEndWith(":compose.https.yaml");
        Value(s, "MESHSTEAD_DOMAIN").ShouldBe("m.example.org");
        Value(s, "Meshstead__PublicUrl").ShouldBe("https://m.example.org");
        Value(s, "Meshstead__Proxy__KnownProxies__0").ShouldBe("172.30.80.2");
        Value(s, "MESHSTEAD_CORE_PUBLISH").ShouldBe("127.0.0.1:8780", "with Caddy in front, the core's plain port stays on this computer");
    }

    /// <summary>On a re-run, 80 and 443 are held by this project's own Caddy: that is not a busy port.</summary>
    [Fact]
    public async Task a_rerun_with_the_domain_accepts_its_own_caddy_on_80_and_443()
    {
        var s = NewScratch();
        s.Listening(80, 443);
        File.WriteAllText(s.Calls + ".ps", "0.0.0.0:80->80/tcp, [::]:80->80/tcp, 0.0.0.0:443->443/tcp, [::]:443->443/tcp\n");

        (await SetupAsync(s, ["--domain", "m.example.org", "--no-build"])).ShouldSucceed("re-run with Caddy up");
    }

    [Fact]
    public async Task a_preview_domain_writes_single_host_preview_env_and_caddyfile()
    {
        var s = NewScratch(s => OwnEnv(s).Replace("Meshstead__PublicUrl=https://m.example.org\n", "", StringComparison.Ordinal));

        var run = await SetupAsync(s, ["--domain", "m.example.org", "--preview-domain", "preview.example.org", "--no-build"]);

        run.ShouldSucceed("run with preview domain");
        Value(s, "COMPOSE_FILE")!.ShouldEndWith(":compose.https.yaml");
        Value(s, "MESHSTEAD_DOMAIN").ShouldBe("m.example.org");
        Value(s, "MESHSTEAD_PREVIEW_DOMAIN").ShouldBe("preview.example.org");
        Value(s, "MESHSTEAD_PREVIEW_URL").ShouldBe("https://preview.example.org");
        Value(s, "MESHSTEAD_CADDYFILE").ShouldBe("./Caddyfile.preview");
        run.Stdout.ShouldContain("live previews on preview.example.org");

        var bytes = Sha(s.Env);
        await Task.Delay(1100, TestContext.Current.CancellationToken);
        var rerun = await SetupAsync(s, ["--domain", "m.example.org", "--preview-domain", "preview.example.org", "--no-build"]);
        rerun.ShouldSucceed("idempotent rerun");
        Sha(s.Env).ShouldBe(bytes);
        rerun.Stdout.ShouldContain("already as it should be");
    }

    [Fact]
    public async Task a_preview_domain_can_be_added_on_a_rerun_when_domain_is_already_set()
    {
        var s = NewScratch(s => OwnEnv(s).Replace("Meshstead__PublicUrl=https://m.example.org\n", "", StringComparison.Ordinal));
        (await SetupAsync(s, ["--domain", "m.example.org", "--no-build"])).ShouldSucceed("initial domain setup");
        Value(s, "MESHSTEAD_PREVIEW_DOMAIN").ShouldBeNull();

        var run = await SetupAsync(s, ["--preview-domain", "preview.example.org", "--no-build"]);

        run.ShouldSucceed("add preview domain on rerun");
        Value(s, "MESHSTEAD_DOMAIN").ShouldBe("m.example.org");
        Value(s, "MESHSTEAD_PREVIEW_DOMAIN").ShouldBe("preview.example.org");
        Value(s, "MESHSTEAD_PREVIEW_URL").ShouldBe("https://preview.example.org");
        Value(s, "MESHSTEAD_CADDYFILE").ShouldBe("./Caddyfile.preview");
    }

    [Theory]
    [InlineData(new[] { "--preview-domain", "preview.example.org", "--no-build" }, "--preview-domain needs --domain")]
    [InlineData(new[] { "--domain", "m.example.org", "--preview-domain", "M.example.org", "--no-build" }, "different host name than --domain")]
    [InlineData(new[] { "--domain", "m.example.org", "--preview-domain", "https://preview.example.org", "--no-build" }, "must be a host name")]
    [InlineData(new[] { "--domain", "m.example.org", "--preview-domain", "*.preview.example.org", "--no-build" }, "must be a host name")]
    public async Task invalid_or_conflicting_preview_domain_stops_before_anything_is_written(string[] args, string messagePart)
    {
        var s = NewScratch();

        var run = await SetupAsync(s, args);

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain(messagePart);
        File.Exists(s.Env).ShouldBeFalse(".env was written");
        Directory.Exists(s.Sandbox).ShouldBeFalse();
        s.CallLines.ShouldBeEmpty();
    }

    [Fact]
    public async Task existing_preview_domain_and_url_are_kept_when_rerun_differs()
    {
        var s = NewScratch(s => OwnEnv(s).Replace("Meshstead__PublicUrl=https://m.example.org\n", "", StringComparison.Ordinal));
        (await SetupAsync(s, ["--domain", "m.example.org", "--preview-domain", "preview.example.org", "--no-build"])).ShouldSucceed("first");

        var second = await SetupAsync(s, ["--domain", "m.example.org", "--preview-domain", "other-preview.example.org", "--no-build"]);

        second.ShouldSucceed("second");
        Value(s, "MESHSTEAD_PREVIEW_DOMAIN").ShouldBe("preview.example.org");
        Value(s, "MESHSTEAD_PREVIEW_URL").ShouldBe("https://preview.example.org");
        second.Stdout.ShouldContain("MESHSTEAD_PREVIEW_DOMAIN stays preview.example.org");
        second.Stdout.ShouldContain("MESHSTEAD_PREVIEW_URL stays https://preview.example.org");
    }

    /// <summary>Review Focus 5: run without sudo, setup says so in one sentence and writes nothing.</summary>
    [Fact]
    public async Task without_sudo_nothing_is_written()
    {
        var s = NewScratch();

        var run = await SetupAsync(s, ["--url", "https://m.example.org"], env => env["FAKE_EUID"] = "1000");

        run.Exit.ShouldNotBe(0);
        run.Stderr.Trim().Split('\n').ShouldHaveSingleItem().ShouldContain("sudo");
        File.Exists(s.Env).ShouldBeFalse();
        Directory.Exists(s.Sandbox).ShouldBeFalse();
        s.CallLines.ShouldBeEmpty();
    }

    /// <summary>
    /// No usable KVM (no device, or one of root's group, which is never given to the sandbox) is not an error: no microVM file or values,
    /// no root image, and the summary says workspaces are off and why.
    /// </summary>
    [Theory]
    [InlineData("/nonexistent/kvm", "is missing")]
    [InlineData("/dev/null", "belongs to group 0")]
    public async Task no_kvm_is_not_an_error_and_says_workspaces_are_off(string device, string why)
    {
        var s = NewScratch(s => OwnEnv(s));

        var run = await SetupAsync(s, [], env => env["MESHSTEAD_KVM_DEVICE"] = device);

        run.ShouldSucceed("run without KVM");
        Value(s, "COMPOSE_FILE").ShouldBe("compose.yaml");
        Value(s, "MESHSTEAD_KVM_GID").ShouldBeNull();
        run.Stdout.ShouldContain(device + " " + why);
        run.Stdout.ShouldContain("workspace tools are off");
        s.CallLines.ShouldContain("docker compose build core sandbox");
        s.CallLines.ShouldNotContain(l => l.Contains("fetch.sh", StringComparison.Ordinal) || l.Contains("root-builder", StringComparison.Ordinal), "the root image was built without KVM");
    }

    [Fact]
    public async Task another_architecture_is_refused_before_anything_is_written()
    {
        var s = NewScratch(s => OwnEnv(s));
        var before = Sha(s.Env);

        var run = await SetupAsync(s, NoBuild, env => env["MESHSTEAD_SETUP_ARCH"] = "aarch64");

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain("only on x86_64 for now; this computer is aarch64.");
        Sha(s.Env).ShouldBe(before);
        Directory.Exists(s.Sandbox).ShouldBeFalse();
    }

    [Fact]
    public async Task no_url_and_no_terminal_stops_with_how_to_pass_one()
    {
        var s = NewScratch();

        var run = await SetupAsync(s, NoBuild);

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain("--url https://");
        File.Exists(s.Env).ShouldBeFalse();
    }

    /// <summary>A host whose kvm group changed gets the new group, the one value a run replaces; the owner's memory, CPUs and limit stay.</summary>
    [Fact]
    public async Task a_changed_kvm_group_changes_only_that_line()
    {
        var s = NewScratch(s => OwnEnv(s, "MESHSTEAD_KVM_GID=1\nMESHSTEAD_SANDBOX_MEMORY_MB=4096\nMESHSTEAD_SANDBOX_CPUS=3\nMESHSTEAD_SANDBOX_LIMIT_MB=5000\n"));
        var gid = KvmGid();

        (await SetupAsync(s, NoBuild)).ShouldSucceed("run");

        Value(s, "MESHSTEAD_KVM_GID").ShouldBe(gid.ToString(CultureInfo.InvariantCulture));
        Value(s, "MESHSTEAD_SANDBOX_MEMORY_MB").ShouldBe("4096", "the owner's memory was overwritten");
        Value(s, "MESHSTEAD_SANDBOX_CPUS").ShouldBe("3", "the owner's CPU count was overwritten");
        Value(s, "MESHSTEAD_SANDBOX_LIMIT_MB").ShouldBe("5000");
        File.ReadAllLines(s.Env).Count(l => l.StartsWith("MESHSTEAD_KVM_GID=", StringComparison.Ordinal)).ShouldBe(1, "the gid line was added again");
    }

    /// <summary>
    /// <c>COMPOSE_FILE</c> is setup's to reconcile: a stale microVM file stops setup without KVM, the files setup owns come first in
    /// their order and the operator's own entries follow in theirs (one with sed's characters in its name intact).
    /// </summary>
    [Fact]
    public async Task compose_file_is_reconciled()
    {
        await MicroVmsWithoutKvmStop("COMPOSE_FILE=compose.yaml:compose.microvm.yaml:compose.extra.yaml\n");

        KvmGid();
        var own = NewScratch(s => OwnEnv(s, "COMPOSE_FILE=a&b|c\\d.yaml:compose.yaml\n"));
        (await SetupAsync(own, NoBuild)).ShouldSucceed("KVM");
        Value(own, "COMPOSE_FILE").ShouldBe("compose.yaml:compose.microvm.yaml:a&b|c\\d.yaml");
    }

    /// <summary>
    /// A <c>./</c> before a file setup owns is the same file: a stale <c>./compose.microvm.yaml</c> stops setup without KVM as the bare name does.
    /// </summary>
    [Fact]
    public async Task compose_file_entries_spelled_with_dot_slash_are_reconciled_too()
    {
        await MicroVmsWithoutKvmStop("COMPOSE_FILE=compose.yaml:./compose.microvm.yaml\n");
    }

    /// <summary>
    /// Review Focus 1 (follow-ups): an install whose COMPOSE_FILE names the microVM file, run while /dev/kvm is missing, is not turned
    /// into one without workspaces: setup stops, names the device and both ways, and leaves .env as it was.
    /// </summary>
    private async Task MicroVmsWithoutKvmStop(string composeLine)
    {
        var s = NewScratch(s => OwnEnv(s, composeLine));
        var before = Sha(s.Env);

        var run = await SetupAsync(s, NoBuild, env => env["MESHSTEAD_KVM_DEVICE"] = "/nonexistent/kvm");

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain("/nonexistent/kvm is missing");
        run.Stderr.ShouldContain("remove compose.microvm.yaml from COMPOSE_FILE");
        run.Stderr.ShouldContain("nothing was changed");
        Sha(s.Env).ShouldBe(before);
    }

    /// <summary>Compose expands a $ in .env, so a URL holding one would not be the address the core starts with: refused, unechoed.</summary>
    [Fact]
    public async Task a_url_with_a_dollar_is_refused()
    {
        var s = NewScratch();

        var run = await SetupAsync(s, ["--url", "https://m.example.org/$HOME", "--no-build"]);

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain("--url must be");
        run.Stderr.ShouldContain("nothing was changed");
        run.Stderr.ShouldNotContain("$HOME");
        File.Exists(s.Env).ShouldBeFalse(".env was written");
    }

    /// <summary>Review Focus 4 (follow-ups): a second setup while one runs (the lock on deploy/) stops before reading .env.</summary>
    [Fact]
    public async Task a_second_setup_while_one_runs_stops_and_changes_nothing()
    {
        var s = NewScratch(s => OwnEnv(s));
        var before = Sha(s.Env);
        using var holder = Process.Start(new ProcessStartInfo("/usr/bin/flock", [s.Deploy, "/bin/sleep", "30"]))!;
        try
        {
            // The holder has the lock once flock -n on the folder fails.
            for (var i = 0; i < 50 && TryLock(s.Deploy); i++) await Task.Delay(100);
            TryLock(s.Deploy).ShouldBeFalse("the holder never took the lock");

            var run = await SetupAsync(s, NoBuild);

            run.Exit.ShouldNotBe(0);
            run.Stderr.ShouldContain("is running for this install");
            Sha(s.Env).ShouldBe(before);
            s.CallLines.ShouldBeEmpty();
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
        }
    }

    private static bool TryLock(string path)
    {
        using var p = Process.Start("/usr/bin/flock", ["-n", path, "/bin/true"])!;
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    /// <summary>The key is made by <c>keys.sh init</c> when there is none, and a second run leaves it alone.</summary>
    [Fact]
    public async Task the_secrets_key_is_made_once()
    {
        var s = NewScratch(s => OwnEnv(s));

        var first = await SetupAsync(s, NoBuild);
        (await SetupAsync(s, NoBuild)).ShouldSucceed("second run");

        first.ShouldSucceed("first run");
        first.Stdout.ShouldContain("password manager");
        s.CallLines.Where(l => l.StartsWith("keys.sh", StringComparison.Ordinal)).ShouldBe(["keys.sh init"]);
    }

    /// <summary>
    /// The sandbox's folder is made by root and given to the number (<c>chown -h</c>, which never follows a link), and everything below it
    /// is made by that number itself, with setpriv: sudo refuses a number no account has.
    /// </summary>
    [Fact]
    public async Task the_folders_are_made_by_the_sandbox_number()
    {
        var s = NewScratch(s => $"Meshstead__PublicUrl=https://m.example.org\nMESHSTEAD_SANDBOX_DIR={s.Sandbox}\n");

        (await SetupAsync(s, NoBuild)).ShouldSucceed("run");

        s.CallLines.ShouldContain($"chown -h 10002:10002 -- {s.Sandbox}");
        s.CallLines.ShouldContain(l => l.StartsWith($"setpriv --reuid=10002 --regid=10002 --clear-groups install -d -m 0700 -- {s.Sandbox}/vm ", StringComparison.Ordinal),
            string.Join("\n", s.CallLines));
        foreach (var folder in new[] { "", "vm", "vm/shared", "vm/shared/empty" })
            File.GetUnixFileMode(Path.Combine(s.Sandbox, folder)).ShouldBe(Mode0700, folder);
    }

    /// <summary>
    /// <c>setup.sh</c> runs as root, and the sandbox's number owns its folder, so it can plant a link where a folder goes. A link (or a file,
    /// or a folder of another owner) at the folder or any folder below it is refused with its sentence before anything is changed:
    /// <c>.env</c> is the bytes it was, nothing is run, no further folder is made, and the link's target keeps its mode and its owner.
    /// </summary>
    [Theory]
    [InlineData("", "a link")]
    [InlineData("vm", "a link")]
    [InlineData("vm/shared", "a link")]
    [InlineData("vm/shared/empty", "a link")]
    [InlineData("vm/shared/empty", "a dangling link")]
    [InlineData("vm/shared/empty", "a file")]
    [InlineData("", "a folder of another owner")]
    public async Task a_link_a_file_or_a_stranger_at_a_sandbox_folder_path_is_refused_and_nothing_is_changed(string path, string plant)
    {
        var s = NewScratch(s => OwnEnv(s));
        var target = Path.Combine(s.Root, "victim");
        Directory.CreateDirectory(target);
        var worldReadable = Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(target, worldReadable);
        var owner = HostStat.Of(target)!.Value;
        // The folders above the planted one are the number's own, as a first run leaves them.
        var planted = Path.Combine(s.Sandbox, path).TrimEnd('/');
        for (var parent = Path.GetDirectoryName(planted)!; parent.Length >= s.Sandbox.Length; parent = Path.GetDirectoryName(parent)!)
            Directory.CreateDirectory(parent, Mode0700);
        switch (plant)
        {
            case "a link": File.CreateSymbolicLink(planted, target); break;
            case "a dangling link": File.CreateSymbolicLink(planted, Path.Combine(s.Root, "nowhere")); break;
            case "a file": File.WriteAllText(planted, ""); break;
            default:
                // Another owner: the number the .env names is not the one that owns the folder.
                Directory.CreateDirectory(planted);
                Put(s.Env, File.ReadAllText(s.Env).Replace("MESHSTEAD_SANDBOX_UID=" + Id("-u"), "MESHSTEAD_SANDBOX_UID=" + (int.Parse(Id("-u"), CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
                break;
        }
        var before = Sha(s.Env);
        var made = Directory.EnumerateFileSystemEntries(s.Root, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(s.Bin, StringComparison.Ordinal)).Order().ToList();

        var run = await SetupAsync(s, NoBuild);

        run.Exit.ShouldNotBe(0, "setup.sh went on over " + plant + " at " + path);
        run.Stderr.ShouldContain(planted + " is a link, is not a folder, or does not belong to the sandbox's number");
        run.Stderr.ShouldContain("nothing was changed");
        Sha(s.Env).ShouldBe(before, ".env was written");
        s.CallLines.ShouldBeEmpty("something was run or built before the refusal");
        Directory.EnumerateFileSystemEntries(s.Root, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(s.Bin, StringComparison.Ordinal)).Order().ToList().ShouldBe(made, "a folder was made");
        var after = HostStat.Of(target)!.Value;
        (after.Uid, after.Gid, after.Permissions).ShouldBe((owner.Uid, owner.Gid, owner.Permissions), "the link's target was changed");
        Directory.EnumerateFileSystemEntries(target).ShouldBeEmpty("something was made inside the link's target");
    }

    /// <summary>
    /// Setup builds (compose's images, and with KVM the root image) and starts nothing: no <c>compose up</c>, no start, no run but
    /// build-images.sh's copy-out, which has no network. Its last lines say what to run next.
    /// </summary>
    [Fact]
    public async Task setup_starts_no_container()
    {
        var s = NewScratch(s => OwnEnv(s));
        KvmGid();

        var run = await SetupAsync(s, []);

        run.ShouldSucceed("run");
        s.CallLines.ShouldContain("docker compose build core sandbox");
        s.CallLines.ShouldContain(l => l.StartsWith("docker build -t meshstead-root-builder:local", StringComparison.Ordinal));
        s.CallLines.ShouldNotContain(l => l.Contains(" up", StringComparison.Ordinal) || l.Contains(" start", StringComparison.Ordinal) || l.Contains(" restart", StringComparison.Ordinal)
            || (l.Contains(" run ", StringComparison.Ordinal) && !l.StartsWith("docker run --rm --network none ", StringComparison.Ordinal)), string.Join("\n", s.CallLines));
        run.Stdout.ShouldContain("&& docker compose up -d\n");
        run.Stdout.ShouldContain("setup-link");
    }

    /// <summary>
    /// No Docker answers, rootful Podman's socket does, and so does <c>/var/run/docker.sock</c> (podman-docker's link), which Compose uses:
    /// the engine is Podman, no <c>DOCKER_HOST</c> is written, the builds call podman, and the summary names podman-restart.service.
    /// Without the Docker socket, setup stops with how to make one, before writing anything.
    /// </summary>
    [Fact]
    public async Task podman_is_found_when_docker_is_not()
    {
        KvmGid();
        var missing = NewScratch(s => OwnEnv(s));
        File.WriteAllText(missing.Calls + ".no-docker", "");
        File.WriteAllText(missing.Calls + ".podman-sock", "");
        var before = Sha(missing.Env);
        var refused = await SetupAsync(missing, []);
        refused.Exit.ShouldNotBe(0);
        refused.Stderr.ShouldContain("podman-docker");
        Sha(missing.Env).ShouldBe(before);

        var s = NewScratch(s => OwnEnv(s));
        File.WriteAllText(s.Calls + ".no-docker", "");
        File.WriteAllText(s.Calls + ".podman-sock", "");
        File.WriteAllText(s.Calls + ".docker-sock", "");

        var run = await SetupAsync(s, []);

        run.ShouldSucceed("run under Podman");
        Value(s, "MESHSTEAD_ENGINE").ShouldBe("podman");
        Value(s, "DOCKER_HOST").ShouldBeNull();
        s.CallLines.ShouldContain(l => l.StartsWith("podman build -t meshstead-root-builder:local", StringComparison.Ordinal));
        s.CallLines.ShouldNotContain(l => l.StartsWith("docker build", StringComparison.Ordinal));
        run.Stdout.ShouldContain("podman-restart.service");
    }

    /// <summary><c>--engine podman</c> wins over a Docker that answers.</summary>
    [Fact]
    public async Task engine_flag_wins()
    {
        KvmGid();
        var s = NewScratch(s => OwnEnv(s));
        File.WriteAllText(s.Calls + ".podman-sock", "");
        File.WriteAllText(s.Calls + ".docker-sock", "");

        (await SetupAsync(s, ["--engine", "podman"])).ShouldSucceed("run");

        Value(s, "MESHSTEAD_ENGINE").ShouldBe("podman");
        Value(s, "DOCKER_HOST").ShouldBeNull();
        s.CallLines.ShouldContain(l => l.StartsWith("podman build -t meshstead-root-builder:local", StringComparison.Ordinal));
        s.CallLines.ShouldNotContain(l => l.StartsWith("docker build", StringComparison.Ordinal));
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

    /// <summary>Review Focus 3 (follow-ups): the guest image's archive needs its size and a GiB in the work folder; short of that, stop before saving.</summary>
    [Fact]
    public async Task build_images_stops_before_saving_when_the_work_folder_has_no_room()
    {
        var s = NewScratch();
        Put(Path.Combine(s.Bin, "df"), "#!/bin/bash\necho '    Avail'\necho ' 1073741824'\n", executable: true);

        var run = await Run.Async("/bin/bash", [Path.Combine(s.Deploy, "vm/build-images.sh"), s.Sandbox], TimeSpan.FromSeconds(60),
            new Dictionary<string, string>(ScriptEnv(s)) { ["FAKE_IMAGE_SIZE"] = "3221225472" });

        run.Exit.ShouldNotBe(0);
        run.Stderr.ShouldContain($"{s.Tmp} has 1024 MiB free");
        run.Stderr.ShouldContain("needs about 4096 MiB");
        s.CallLines.ShouldNotContain(l => l.StartsWith("docker save", StringComparison.Ordinal));
    }

    /// <summary>A build that fails after the builder image exists still removes it (the EXIT trap).</summary>
    [Fact]
    public async Task a_failed_build_removes_the_builder_image()
    {
        var s = NewScratch();
        File.WriteAllText(s.Calls + ".fail-run", "");

        var run = await RunAsync(s, "vm/build-images.sh", s.Sandbox);

        run.Exit.ShouldNotBe(0);
        s.CallLines.ShouldContain("docker image rm meshstead-root-builder:local");
    }

    /// <summary>Review Focus 3 (follow-ups): a killed build's work folder (named for this install) is removed by the next run; another install's is not.</summary>
    [Fact]
    public async Task old_work_folders_of_this_install_are_swept()
    {
        var s = NewScratch();
        var tag = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s.Deploy)))[..8];
        var mine = Path.Combine(s.Tmp, $"meshstead-build.{tag}.old");
        var theirs = Path.Combine(s.Tmp, "meshstead-build.00000000.old");
        Put(Path.Combine(mine, "guest.tar"), "x");
        Put(Path.Combine(theirs, "guest.tar"), "x");

        (await RunAsync(s, "vm/build-images.sh", s.Sandbox)).ShouldSucceed("build-images.sh");

        Directory.Exists(mine).ShouldBeFalse("this install's old work folder was left");
        Directory.Exists(theirs).ShouldBeTrue("another install's work folder was removed");
        Directory.EnumerateDirectories(s.Tmp, "meshstead-*").ShouldBe([theirs], "this run left its own work folders");
    }

    // ---- the scripts themselves ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("setup.sh")]
    [InlineData("vm/setup.sh")]
    [InlineData("vm/build-images.sh")]
    [InlineData("vm/build-root.sh")]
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

        var scripts = new[] { "setup.sh", "env-file.sh", "vm/setup.sh", "vm/build-images.sh", "vm/build-root.sh" }.Select(f => Path.Combine(Repo, "deploy", f)).ToList();
        var run = await Run.Async(shellcheck, scripts, TimeSpan.FromSeconds(60));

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
