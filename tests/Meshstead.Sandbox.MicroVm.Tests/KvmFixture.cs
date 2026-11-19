using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Meshstead.Sandbox.MicroVm;
using Meshstead.TestSupport;

// MicroVMs are a Linux backend: so is every row about them.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Meshstead.Sandbox.MicroVm.Tests;

[CollectionDefinition("kvm")]
public sealed class KvmCollection : ICollectionFixture<KvmFixture>;

/// <summary>
/// The microVM rows' host: KVM, the account's own systemd user manager, and the guest kit built from this checkout.
/// <para>
/// First the two checks a VM row cannot run without (the doctor's checks 3 and 4, plan §6): a probe unit of the user manager is in
/// the <c>kvm</c> group, opens <c>/dev/kvm</c> read-write, and has the memory and pids controllers in its own cgroup. When one fails,
/// <see cref="RequireOrSkip"/> skips every VM row with that check's sentence, or fails it when <c>MESHSTEAD_REQUIRE_KVM=1</c>.
/// </para>
/// <para>
/// Then the kit, under the VM folder of the tests (<c>MESHSTEAD_TEST_VM_DIR</c>, default <c>~/vm/test</c>), in a folder named by a
/// hash of what makes it (the runtime image's tag, <c>build-root.sh</c>, <c>fetch.sh</c>, <c>versions.env</c>): the pinned VMM and
/// kernel (<c>deploy/vm/fetch.sh</c>), the runtime image in the account's rootless Podman (built when missing) and the root image
/// (<c>deploy/vm/build-root.sh</c>). A kit that cannot be made fails the rows: it is not a skip.
/// </para>
/// </summary>
public sealed class KvmFixture : IAsyncLifetime
{
    public const string Podman = "/usr/bin/podman";
    public const string Debugfs = "/usr/sbin/debugfs";

    private static readonly string Repo = RepoRoot();
    private static readonly string Deploy = Path.Combine(Repo, "deploy");

    /// <summary>Why VM rows cannot run here, in the doctor's words; null when they can.</summary>
    public string? Unusable { get; private set; }
    /// <summary>The kit's VM folder (service and host path alike: the tests run on the host).</summary>
    public string VmDirectory { get; private set; } = "";
    public PathMap Paths => new(VmDirectory, VmDirectory);
    /// <summary>This run's prefix: every machine of this run is named by it.</summary>
    public string Prefix { get; } = "mstest-" + Guid.NewGuid().ToString("N")[..8];
    public string Image { get; } = SandboxImageBuild.Tag(Deploy);
    public VmmUnit Units { get; } = new();

    public async ValueTask InitializeAsync()
    {
        Unusable = await ProbeAsync();
        if (Unusable is not null) return;

        var root = Environment.GetEnvironmentVariable("MESHSTEAD_TEST_VM_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "vm", "test");
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var recipe = Image + "\n" + string.Join("\n", new[] { "build-root.sh", "fetch.sh", "versions.env" }
            .Select(f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Deploy, "vm", f))))));
        VmDirectory = Path.Combine(root, "kit-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recipe)))[..12]);
        Directory.CreateDirectory(VmDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        (await Run.Async("/bin/bash", [Path.Combine(Deploy, "vm", "fetch.sh"), VmDirectory], TimeSpan.FromMinutes(5))).ShouldSucceed("fetch.sh");
        if ((await Run.Async(Podman, ["image", "exists", Image], TimeSpan.FromSeconds(30))).Exit != 0)
            await BuildImageAsync();
        var id = (await Run.Async(Podman, ["image", "inspect", "--format", "{{.Id}}", Image], TimeSpan.FromSeconds(30))).Stdout.Trim();
        var rootJson = Path.Combine(MachineFolders.Shared(VmDirectory), "root.json");
        if (!File.Exists(rootJson) || !File.ReadAllText(rootJson).Contains(id, StringComparison.Ordinal))
            (await Run.Async("/bin/bash", [Path.Combine(Deploy, "vm", "build-root.sh"), Image, VmDirectory], TimeSpan.FromMinutes(5)))
                .ShouldSucceed("build-root.sh");
        Record($"kit {VmDirectory} image {Image} ({id[..12]})");
    }

    public ValueTask DisposeAsync()
    {
        // Machines remove their own folders; an empty k/ is left for the next run.
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Builds the runtime image under its tag from exactly the files its tag hashes (<see cref="SandboxImageBuild.ContextFiles"/>),
    /// copied into a folder of their own: nothing else of deploy/ (a .env among it) reaches the build.
    /// </summary>
    private async Task BuildImageAsync()
    {
        var context = Path.Combine(Path.GetTempPath(), "mstest-ctx-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            foreach (var file in SandboxImageBuild.ContextFiles(Deploy))
            {
                var target = Path.Combine(context, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(Deploy, file), target);
            }
            (await Run.Async(Podman, ["build", "-q", "-t", Image, "-f", Path.Combine(context, SandboxImageBuild.Dockerfile), context],
                TimeSpan.FromMinutes(20))).ShouldSucceed("podman build of the runtime image");
        }
        finally
        {
            if (Directory.Exists(context)) Directory.Delete(context, recursive: true);
        }
    }

    /// <summary>Skips the row with the reason VM rows cannot run here, or fails it when <c>MESHSTEAD_REQUIRE_KVM=1</c>.</summary>
    public void RequireOrSkip()
    {
        if (Unusable is null) return;
        if (Environment.GetEnvironmentVariable("MESHSTEAD_REQUIRE_KVM") == "1")
            Assert.Fail("MESHSTEAD_REQUIRE_KVM=1, and the VM rows cannot run: " + Unusable);
        Assert.Skip(Unusable);
    }

    /// <summary>Appends a measured fact to <c>facts.log</c> beside the kits, so a run's numbers outlive its output.</summary>
    public void Record(string fact)
    {
        var line = $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {fact}\n";
        var folder = Path.GetDirectoryName(VmDirectory);
        if (folder is null || VmDirectory.Length == 0) return;
        lock (this) File.AppendAllText(Path.Combine(folder, "facts.log"), line);
    }

    /// <summary>The doctor's checks 3 and 4: the user manager runs a unit that is in kvm, opens /dev/kvm and has memory and pids.</summary>
    private static async Task<string?> ProbeAsync()
    {
        const string NoKvm = "The sandbox account can't open /dev/kvm. Run deploy/vm/setup.sh, which adds it to the kvm group; its user session must then restart.";
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/kvm")) return "This computer has no /dev/kvm, so it cannot run microVMs.";
        if (!File.Exists(VmmUnit.SystemdRun)) return "systemd-run is not installed, so no microVM can be started here.";
        Run.Outcome probe;
        try
        {
            probe = await Run.Async(VmmUnit.SystemdRun, ["--user", "--wait", "--pipe", "--collect", "--quiet", "--property=RuntimeMaxSec=5", "--",
                "/bin/sh", "-c", "id -G; cat /sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup)/cgroup.controllers; if test -r /dev/kvm -a -w /dev/kvm; then echo kvm-rw; fi"],
                TimeSpan.FromSeconds(15));
        }
        catch (Exception e) when (e is TimeoutException or System.ComponentModel.Win32Exception)
        {
            return "This account's systemd user manager does not answer (" + e.Message + ").";
        }
        if (probe.Exit != 0) return "This account's systemd user manager does not answer: " + probe.Stderr.Trim();
        var lines = probe.Stdout.Split('\n');
        var kvmGid = File.ReadLines("/etc/group").Select(l => l.Split(':')).FirstOrDefault(f => f[0] == "kvm")?[2];
        if (kvmGid is null || !lines[0].Split(' ').Contains(kvmGid) || !probe.Stdout.Contains("kvm-rw", StringComparison.Ordinal)) return NoKvm;
        var controllers = lines.Length > 1 ? lines[1].Split(' ') : [];
        if (!controllers.Contains("memory") || !controllers.Contains("pids"))
            return "The memory and pids controllers are not delegated to this account's units, so a VMM would run without limits.";
        return null;
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Meshstead.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("The repository root (Meshstead.slnx) was not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>Runs a program (absolute path, argument list, a time bound) and keeps all of its output.</summary>
internal static class Run
{
    public sealed record Outcome(int Exit, string Stdout, string Stderr)
    {
        public void ShouldSucceed(string what) =>
            Exit.ShouldBe(0, $"{what} failed ({Exit}):\n{Stdout}\n{Stderr}");
    }

    public static async Task<Outcome> Async(string program, IReadOnlyList<string> args, TimeSpan limit, IReadOnlyDictionary<string, string>? env = null)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) start.Environment[k] = v;
        using var p = Process.Start(start)!;
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(limit);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException($"{program} {string.Join(' ', args)} did not finish within {limit}.");
        }
        return new Outcome(p.ExitCode, await stdout, await stderr);
    }
}

/// <summary>
/// One machine of the tests, made the product's way (its folders by <see cref="MachineFolders"/>, its disks by
/// <see cref="MachineFolders.CreateSparseExt4"/>, its unit by <see cref="VmmUnit"/>), booted with <c>meshstead.test=1</c> and a test
/// disk: <c>test.img</c> holds the script (a tar after the first 4 MiB) and gets the guest's output (the first 4 MiB, raw bytes).
/// The script may call <c>say &lt;text&gt;</c>, which sends one line to the host over vsock (port <see cref="SayPort"/>) and
/// prints the host's answer.
/// </summary>
internal sealed class TestMachine : IAsyncDisposable
{
    public const int SayPort = 5000;
    private const int OutputBytes = 4 << 20;

    /// <summary>Put before every script: the guest end of <c>say</c>.</summary>
    public const string Prelude = """
        say() { printf '%s\n' "$*" | "$RO"/usr/bin/socat -t 30 - VSOCK-CONNECT:2:5000,shut-none; }

        """;

    private readonly KvmFixture _kvm;
    private readonly List<GuestChannel> _channels = [];

    private TestMachine(KvmFixture kvm, string key, VmmSpec spec)
    {
        _kvm = kvm;
        Key = key;
        Spec = spec;
        Unit = VmmUnit.Name(kvm.Prefix, spec.Folders.Id16);
    }

    public string Key { get; }
    public VmmSpec Spec { get; private set; }
    public MachineFolders Folders => Spec.Folders;
    public string Unit { get; }
    /// <summary>Started just before the unit is.</summary>
    public Stopwatch Clock { get; } = new();

    public static async Task<TestMachine> CreateAsync(KvmFixture kvm, int memoryMb = 2048, double cpus = 2, int workspaceGb = 2,
        IReadOnlyDictionary<string, string>? workspaceFiles = null, bool makeDisks = true)
    {
        var key = "p-" + Guid.NewGuid().ToString("N") + "-test";
        var folders = MachineFolders.For(kvm.VmDirectory, kvm.Prefix, key);
        folders.Create();
        var spec = new VmmSpec(folders, GuestProfile.Person, cpus, memoryMb, PidsLimit: 1024, TmpfsMb: 512, Layer: true, RuntimeMaxSeconds: 240) { TestDisk = true };
        var machine = new TestMachine(kvm, key, spec);
        if (makeDisks) await machine.MakeDisksAsync(workspaceGb, workspaceFiles);
        return machine;
    }

    public async Task MakeDisksAsync(int workspaceGb, IReadOnlyDictionary<string, string>? workspaceFiles = null)
    {
        await MachineFolders.CreateSparseExt4(Folders.WorkspaceImage, workspaceGb, ownerUid: 10001);
        await MachineFolders.CreateSparseExt4(Folders.LayerImage, 1);
        foreach (var (name, text) in workspaceFiles ?? new Dictionary<string, string>())
            await WriteIntoImageAsync(Folders.WorkspaceImage, name, text);
    }

    /// <summary>Writes a file into an image the host made and no guest has booted (debugfs, the tests only).</summary>
    public static async Task WriteIntoImageAsync(string image, string name, string text)
    {
        var local = Path.Combine(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
        await File.WriteAllTextAsync(local, text);
        try
        {
            (await Run.Async(KvmFixture.Debugfs, ["-w", "-R", $"write {local} {name}", image], TimeSpan.FromSeconds(30))).ShouldSucceed("debugfs write");
        }
        finally
        {
            File.Delete(local);
        }
    }

    public VmmSpec With(Func<VmmSpec, VmmSpec> change) => Spec = change(Spec);

    /// <summary>Listens where cloud-hypervisor connects when the guest connects to the host on <paramref name="port"/>.</summary>
    public GuestChannel Listen(int port, Func<string, Task<string>> answer) => Listen(Folders.GuestToHostSocket(port), answer);

    public GuestChannel Listen(string socketPath, Func<string, Task<string>> answer)
    {
        var channel = new GuestChannel(socketPath, Clock, answer);
        _channels.Add(channel);
        return channel;
    }

    /// <summary>Writes the test disk and starts the unit; the clock starts just before.</summary>
    public async Task StartAsync(string script, IReadOnlyDictionary<string, byte[]>? files = null)
    {
        await WriteTestDiskAsync(Prelude + script, files);
        Clock.Restart();
        await _kvm.Units.StartAsync(Unit, Spec, _kvm.Paths, CancellationToken.None);
    }

    /// <summary>Waits until the unit has ended and returns what the script printed (its last line is <c>meshstead-test-exit N</c>).</summary>
    public async Task<string> WaitAsync(TimeSpan limit)
    {
        var deadline = Stopwatch.StartNew();
        while ((await _kvm.Units.StateAsync(Unit, CancellationToken.None)).IsRunning)
        {
            if (deadline.Elapsed > limit)
            {
                await _kvm.Units.KillAsync(Unit, CancellationToken.None);
                throw new TimeoutException($"The machine did not power off within {limit}. Output so far:\n{ReadOutput()}");
            }
            await Task.Delay(100);
        }
        return ReadOutput();
    }

    public async Task<string> RunAsync(string script, IReadOnlyDictionary<string, byte[]>? files = null, TimeSpan? limit = null)
    {
        await StartAsync(script, files);
        return await WaitAsync(limit ?? TimeSpan.FromSeconds(120));
    }

    public string ReadOutput()
    {
        var bytes = new byte[OutputBytes];
        using (var f = File.OpenRead(Folders.TestImage)) f.ReadAtLeast(bytes, OutputBytes, throwOnEndOfStream: false);
        var end = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
    }

    /// <summary>The control group of the running unit, as a path under /sys/fs/cgroup.</summary>
    public async Task<string> CgroupAsync()
    {
        var state = await _kvm.Units.StateAsync(Unit, CancellationToken.None);
        state.ControlGroup.ShouldNotBeNullOrEmpty("the unit is not running");
        return "/sys/fs/cgroup" + state.ControlGroup;
    }

    /// <summary>[4 MiB of zeros for the output][a tar with run and the files], written in full (not sparse).</summary>
    private async Task WriteTestDiskAsync(string script, IReadOnlyDictionary<string, byte[]>? files)
    {
        using var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            await writer.WriteEntryAsync(Entry("run", Encoding.UTF8.GetBytes(script)));
            foreach (var (name, content) in files ?? new Dictionary<string, byte[]>()) await writer.WriteEntryAsync(Entry(name, content));
        }
        var size = (OutputBytes + tar.Length + (1 << 20)) / (1 << 20) * (1 << 20);
        await using var disk = new FileStream(Folders.TestImage, FileMode.Create, FileAccess.Write);
        await disk.WriteAsync(new byte[OutputBytes]);
        tar.Position = 0;
        await tar.CopyToAsync(disk);
        await disk.WriteAsync(new byte[size - disk.Position]);
    }

    private static PaxTarEntry Entry(string name, byte[] content) => new(TarEntryType.RegularFile, name)
    {
        DataStream = new MemoryStream(content),
        Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
    };

    public async ValueTask DisposeAsync()
    {
        foreach (var c in _channels) c.Dispose();
        var state = await _kvm.Units.StateAsync(Unit, CancellationToken.None);
        if (state.IsRunning) await _kvm.Units.KillAsync(Unit, CancellationToken.None);
        for (var i = 0; i < 50 && (await _kvm.Units.StateAsync(Unit, CancellationToken.None)).IsRunning; i++) await Task.Delay(100);
        if (Directory.Exists(Folders.Root)) Directory.Delete(Folders.Root, recursive: true);
    }
}

/// <summary>A unix socket the guest reaches over vsock: one line in, one line out, per connection; each line is kept with its time.</summary>
internal sealed class GuestChannel : IDisposable
{
    private readonly Socket _listener;
    private readonly Stopwatch _clock;
    private readonly Func<string, Task<string>> _answer;
    private readonly CancellationTokenSource _stop = new();

    public GuestChannel(string path, Stopwatch clock, Func<string, Task<string>> answer)
    {
        _clock = clock;
        _answer = answer;
        File.Delete(path);
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(path));
        _listener.Listen(8);
        _ = Task.Run(AcceptAsync);
    }

    public sealed record Line(string Text, TimeSpan SinceStart, DateTimeOffset At);

    public ConcurrentQueue<Line> Lines { get; } = new();

    /// <summary>Waits for a line starting with <paramref name="prefix"/>.</summary>
    public async Task<Line> WaitForAsync(string prefix, TimeSpan limit)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < limit)
        {
            var line = Lines.FirstOrDefault(l => l.Text.StartsWith(prefix, StringComparison.Ordinal));
            if (line is not null) return line;
            await Task.Delay(20);
        }
        throw new TimeoutException($"The guest never said {prefix} (it said: {string.Join(" | ", Lines.Select(l => l.Text))}).");
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try { client = await _listener.AcceptAsync(_stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(Socket client)
    {
        using (client)
        await using (var stream = new NetworkStream(client, ownsSocket: false))
        {
            var buffer = new List<byte>();
            var one = new byte[1];
            while (buffer.Count < 65536 && await stream.ReadAsync(one, _stop.Token) == 1 && one[0] != (byte)'\n') buffer.Add(one[0]);
            var line = new Line(Encoding.UTF8.GetString([.. buffer]), _clock.Elapsed, DateTimeOffset.UtcNow);
            Lines.Enqueue(line);
            var reply = await _answer(line.Text);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), _stop.Token);
            await stream.FlushAsync();
            client.Shutdown(SocketShutdown.Both);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
    }
}

internal static class Parse
{
    public static long Long(string text) => long.Parse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);

    /// <summary>The value after <c>key </c> on the first line that starts with it.</summary>
    public static string After(string output, string key) =>
        output.Split('\n').FirstOrDefault(l => l.StartsWith(key + " ", StringComparison.Ordinal))?[(key.Length + 1)..].Trim()
        ?? throw new ShouldAssertException($"No '{key}' line in the guest's output:\n{output}");
}
