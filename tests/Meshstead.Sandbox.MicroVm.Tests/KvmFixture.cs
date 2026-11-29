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
/// The microVM rows' host: KVM and the guest kit built from this checkout. Every VMM a row starts is a direct child of the test
/// process, started by the product's launcher (<see cref="VmmProcess"/>), as it is a child of the sandbox service in production
/// (D3, option B): no systemd.
/// <para>
/// First the check a VM row cannot run without (the doctor's check 3, plan §6): this process opens <c>/dev/kvm</c> read-write and
/// <c>KVM_GET_API_VERSION</c> returns 12. When it fails, <see cref="RequireOrSkip"/> skips every VM row with that check's sentence,
/// or fails it when <c>MESHSTEAD_REQUIRE_KVM=1</c>.
/// </para>
/// <para>
/// Then the kit, under the VM folder of the tests (<c>MESHSTEAD_TEST_VM_DIR</c>, default <c>~/vm/test</c>), in a folder named by a
/// hash of what makes it (the guest image's tag, which covers the runtime image's and the guest agent's sources,
/// <c>build-root.sh</c>, <c>fetch.sh</c>, <c>versions.env</c>): the pinned VMM and
/// kernel (<c>deploy/vm/fetch.sh</c>), the runtime image in the account's rootless Podman (built when missing) and the root image
/// (<c>deploy/vm/build-root.sh --podman-for-tests</c>). A kit that cannot be made fails the rows: it is not a skip.
/// </para>
/// <para>
/// With <c>MESHSTEAD_TEST_ROOT_IMAGE</c> (a folder holding <c>root.img</c> and <c>root.json</c>, as <c>deploy/vm/build-images.sh</c>
/// writes them) the kit boots that root image instead, and nothing is built: the kit's folder is named by that <c>root.json</c>.
/// </para>
/// </summary>
public sealed partial class KvmFixture : IAsyncLifetime
{
    public const string Podman = "/usr/bin/podman";
    public const string Debugfs = "/usr/sbin/debugfs";

    private static readonly string Repo = RepoRoot();
    private static readonly string Deploy = Path.Combine(Repo, "deploy");

    /// <summary>The environment of every exec the rows send to a guest agent.</summary>
    public static readonly IReadOnlyList<string> GuestEnv = ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", "HOME=/workspace"];

    /// <summary>Why VM rows cannot run here, in the doctor's words; null when they can.</summary>
    public string? Unusable { get; private set; }
    /// <summary>The kit's VM folder (the service's path and the VMM's are one: the tests run on the host).</summary>
    public string VmDirectory { get; private set; } = "";
    /// <summary>This run's prefix: every machine of this run is named by it.</summary>
    public string Prefix { get; } = "mstest-" + Guid.NewGuid().ToString("N")[..8];
    /// <summary>The runtime image (deploy/sandbox-runtime.Dockerfile, the container machines' image).</summary>
    public string Image { get; } = SandboxImageBuild.Tag(Deploy);
    /// <summary>The guest image built on it (deploy/vm/guest-root.Dockerfile: the agent and catatonit), whose root image the VMs boot.</summary>
    public string GuestImage { get; } = GuestRootTag(SandboxImageBuild.Tag(Deploy));

    /// <summary>What the guest image's build reads, relative to the repository's root (its sources, never bin/ or obj/).</summary>
    public static IReadOnlyList<string> GuestContextFiles() =>
    [
        "deploy/vm/guest-root.Dockerfile", "deploy/vm/guest-storage.conf", "deploy/vm/docker", "deploy/vm/meshstead-compose",
        "Directory.Build.props", "nuget.config",
        .. new[] { "src/Meshstead.GuestProtocol", "src/Meshstead.GuestAgent" }.SelectMany(folder =>
            Directory.EnumerateFiles(Path.Combine(Repo, folder), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(Repo, f).Replace(Path.DirectorySeparatorChar, '/'))
                .Where(f => !f.Split('/').Any(part => part is "bin" or "obj"))
                .Order(StringComparer.Ordinal)),
    ];

    /// <summary>The guest image's tag: a hash of the runtime image's tag and of every file of its own context.</summary>
    private static string GuestRootTag(string runtimeTag)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(runtimeTag + "\0"));
        foreach (var file in GuestContextFiles())
        {
            var content = File.ReadAllBytes(Path.Combine(Repo, file));
            hash.AppendData(Encoding.UTF8.GetBytes(file + "\0"));
            hash.AppendData(BitConverter.GetBytes((long)content.Length));
            hash.AppendData(content);
        }
        return "localhost/meshstead-guest-root:test-" + Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    public async ValueTask InitializeAsync()
    {
        Unusable = await ProbeAsync();
        if (Unusable is not null) return;

        var root = Environment.GetEnvironmentVariable("MESHSTEAD_TEST_VM_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "vm", "test");
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var given = Environment.GetEnvironmentVariable("MESHSTEAD_TEST_ROOT_IMAGE");
        var givenJson = string.IsNullOrEmpty(given) ? null : Path.Combine(given, "root.json");
        var recipe = (givenJson is null ? GuestImage : "given " + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(givenJson))))
            + "\n" + string.Join("\n", new[] { "build-root.sh", "fetch.sh", "versions.env" }
            .Select(f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Deploy, "vm", f))))));
        VmDirectory = Path.Combine(root, "kit-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recipe)))[..12]);
        Directory.CreateDirectory(VmDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        (await Run.Async("/bin/bash", [Path.Combine(Deploy, "vm", "fetch.sh"), VmDirectory], TimeSpan.FromMinutes(5))).ShouldSucceed("fetch.sh");
        if (givenJson is not null)
        {
            UseGivenRootImage(given!, givenJson);
            return;
        }
        if ((await Run.Async(Podman, ["image", "exists", Image], TimeSpan.FromSeconds(30))).Exit != 0)
            await BuildImageAsync();
        if ((await Run.Async(Podman, ["image", "exists", GuestImage], TimeSpan.FromSeconds(30))).Exit != 0)
            await BuildGuestImageAsync();
        var id = (await Run.Async(Podman, ["image", "inspect", "--format", "{{.Id}}", GuestImage], TimeSpan.FromSeconds(30))).Stdout.Trim();
        var rootJson = Path.Combine(MachineFolders.Shared(VmDirectory), "root.json");
        if (!File.Exists(rootJson) || !File.ReadAllText(rootJson).Contains(id, StringComparison.Ordinal))
            (await Run.Async("/bin/bash", [Path.Combine(Deploy, "vm", "build-root.sh"), "--podman-for-tests", GuestImage, VmDirectory], TimeSpan.FromMinutes(5)))
                .ShouldSucceed("build-root.sh");
        Record($"kit {VmDirectory} image {Image} guest {GuestImage} ({id[..12]})");
    }

    /// <summary>
    /// Copies the given root image into the kit (once per root.json: the image first, then root.json, each renamed into place), then checks
    /// that the root the rows boot is the one given: the kit's root.json, read as the service reads it, names the given image id.
    /// </summary>
    private void UseGivenRootImage(string given, string givenJson)
    {
        var shared = MachineFolders.Shared(VmDirectory);
        var kitJson = Path.Combine(shared, "root.json");
        if (!File.Exists(kitJson) || !File.ReadAllBytes(kitJson).AsSpan().SequenceEqual(File.ReadAllBytes(givenJson)))
        {
            foreach (var name in new[] { "root.img", "root.json" })
            {
                File.Copy(Path.Combine(given, name), Path.Combine(shared, name + ".partial"), overwrite: true);
                File.Move(Path.Combine(shared, name + ".partial"), Path.Combine(shared, name), overwrite: true);
            }
        }
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(givenJson));
        var id = json.RootElement.GetProperty("imageId").GetString();
        RootImage.Read(VmDirectory).ImageId.ShouldBe(id, "the kit's root image is not the one MESHSTEAD_TEST_ROOT_IMAGE gives");
        Record($"kit {VmDirectory} root image given by {given} ({id![..12]})");
    }

    public ValueTask DisposeAsync()
    {
        // Machines remove their own folders; an empty k/ is left for the next run.
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Builds the runtime image under its tag from exactly the files its tag hashes (<see cref="SandboxImageBuild.ContextFiles"/>),
    /// copied into a folder of their own: nothing else of the repository (deploy/.env among it) reaches the build.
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

    /// <summary>Builds the guest image on the runtime image, from exactly <see cref="GuestContextFiles"/> copied into a folder of their own.</summary>
    private async Task BuildGuestImageAsync()
    {
        var context = Path.Combine(Path.GetTempPath(), "mstest-gctx-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            foreach (var file in GuestContextFiles())
            {
                var target = Path.Combine(context, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(Repo, file), target);
            }
            (await Run.Async(Podman, ["build", "-q", "--build-arg", "RUNTIME_IMAGE=" + Image, "-t", GuestImage,
                "-f", Path.Combine(context, "deploy", "vm", "guest-root.Dockerfile"), context], TimeSpan.FromMinutes(20)))
                .ShouldSucceed("podman build of the guest image");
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

    /// <summary>The doctor's check 3: this process opens /dev/kvm read-write and KVM_GET_API_VERSION returns 12.</summary>
    private static Task<string?> ProbeAsync()
    {
        const string NoKvm = "The sandbox can't use /dev/kvm. Run deploy/vm/setup.sh, which gives the sandbox service /dev/kvm and the kvm group.";
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/kvm")) return Task.FromResult<string?>("This computer has no /dev/kvm, so it cannot run microVMs.");
        try
        {
            using var kvm = new FileStream("/dev/kvm", FileMode.Open, FileAccess.ReadWrite);
            var version = Kvm.ioctl((int)kvm.SafeFileHandle.DangerousGetHandle(), Kvm.KVM_GET_API_VERSION, 0);
            return Task.FromResult(version == 12 ? null : NoKvm + $" (KVM_GET_API_VERSION returned {version}.)");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return Task.FromResult<string?>(NoKvm);
        }
    }

    private static partial class Kvm
    {
        public const nuint KVM_GET_API_VERSION = 0xAE00;
        [System.Runtime.InteropServices.LibraryImport("libc", SetLastError = true)] public static partial int ioctl(int fd, nuint request, nint arg);
    }

    internal static string RepoRoot()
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
/// <see cref="MachineFolders.CreateSparseExt4"/>, its VMM by the product's launcher, <see cref="VmmProcess"/>, here without the
/// agent's Hello: a test boot runs no agent), booted with <c>meshstead.test=1</c> and a test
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

    private readonly List<GuestChannel> _channels = [];

    private TestMachine(string key, VmmSpec spec)
    {
        Key = key;
        Spec = spec;
    }

    public string Key { get; }
    public VmmSpec Spec { get; private set; }
    public MachineFolders Folders => Spec.Folders;
    /// <summary>The running (or last) VMM of this machine.</summary>
    public VmmProcess? Vmm { get; private set; }
    /// <summary>Started just before the VMM is.</summary>
    public Stopwatch Clock { get; } = new();

    public static async Task<TestMachine> CreateAsync(KvmFixture kvm, int memoryMb = 2048, double cpus = 2, int workspaceGb = 2,
        IReadOnlyDictionary<string, string>? workspaceFiles = null, bool makeDisks = true)
    {
        var key = "p-" + Guid.NewGuid().ToString("N") + "-test";
        var folders = MachineFolders.For(kvm.VmDirectory, kvm.Prefix, key);
        folders.Create();
        var spec = new VmmSpec(folders, GuestProfile.Person, cpus, memoryMb, PidsLimit: 1024, TmpfsMb: 512, Layer: true) { TestDisk = true };
        var machine = new TestMachine(key, spec);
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

    /// <summary>Writes the test disk and spawns the VMM; the clock starts just before.</summary>
    public async Task StartAsync(string script, IReadOnlyDictionary<string, byte[]>? files = null)
    {
        await WriteTestDiskAsync(Prelude + script, files);
        if (Vmm is not null) await Vmm.DisposeAsync();
        File.Delete(Folders.VsockSocket); // the last boot's socket (the launcher's caller sweeps it in the product: T6)
        Clock.Restart();
        Vmm = VmmProcess.Spawn(Spec);
    }

    /// <summary>Waits until the VMM has ended and returns what the script printed (its last line is <c>meshstead-test-exit N</c>).</summary>
    public async Task<string> WaitAsync(TimeSpan limit)
    {
        var vmm = Vmm ?? throw new InvalidOperationException("Not started.");
        if (await Task.WhenAny(vmm.Exited, Task.Delay(limit)) != vmm.Exited)
        {
            await vmm.KillAsync();
            throw new TimeoutException($"The machine did not power off within {limit}. Output so far:\n{ReadOutput()}");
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

    /// <summary>The VMM's CPU time so far (all its threads), from /proc/&lt;pid&gt;/stat, in microseconds.</summary>
    public long CpuMicroseconds()
    {
        var vmm = Vmm ?? throw new InvalidOperationException("Not started.");
        var stat = File.ReadAllText($"/proc/{vmm.Pid}/stat");
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        // Fields 14 and 15 of the file (utime, stime), in clock ticks of 1/100 s; the split starts at field 3.
        return (Parse.Long(fields[11]) + Parse.Long(fields[12])) * 10_000;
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
        if (Vmm is not null) await Vmm.DisposeAsync();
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
