// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Net;
using System.Net.Http.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The container backend's calls on the engine, pinned. Each scenario runs the sandbox service as it is deployed (the public host
/// builder) on real rootless Podman, with the one <see cref="IDockerClient"/> the host registers replaced by a
/// <see cref="RecordingDockerClient"/>, and compares every call it made (in order, reads included, with its key arguments and its
/// outcome; <see cref="CallLog"/>) with <c>Golden/&lt;scenario&gt;.txt</c>, byte for byte. A refactor that moves, adds or drops an
/// engine call, or changes what one asks for, turns its scenario red.
/// <para>
/// The idle reaper's own timer never fires here (<see cref="GoldenClock"/>), so no pass of its own lands among a scenario's calls; a
/// scenario that needs an idle pass runs it itself, as other suites do. The start pass at the host's start is recorded.
/// </para>
/// <para>
/// What the goldens hold besides this code's calls, so a host unlike the test host can tell why one differs:
/// <list type="bullet">
/// <item>The engine's own answers: the state names (<c>created</c>, <c>running</c>, <c>exited</c>), and <c>error 500</c> for an exec made in a
/// stopped container (Podman 5.7.0 answers 500, not 409).</item>
/// <item>The CPU limit each machine is made with (<c>cpus=</c>), which is 0 unless the cpu cgroup controller is delegated to the user the engine
/// runs as. <see cref="HostAsync"/> refuses to run on a host without it, with a sentence that says so.</item>
/// <item>The engine's list order. <c>start_pass</c> walks the engine's container list in the order the engine returns it, and Podman's list is
/// unsorted: on its sqlite database (the default for a new install from Podman 5, and what the test host runs, Podman 5.7.0) the order is the order of creation,
/// which the scenario fixes; on a boltdb database it is by id, which is random, and that scenario would not be stable.</item>
/// </list>
/// </para>
/// <para>
/// When a scenario differs, what it recorded is written to <c>golden-actual/&lt;scenario&gt;.txt</c> in the test's output folder. A
/// golden is changed only on purpose, by copying that file over it, in a change whose review reads the difference.
/// </para>
/// </summary>
[Collection("podman")]
public sealed class ClientCallGoldenTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly GoldenClock _clock = new();
    private readonly CallLog _log = new CallLog()
        .Literal(PodmanFixture.Image, "<image>")
        .Literal(SharedFolder(podman.Endpoint), "<shared>")
        .Literal(MissingImage, "<missing image>");
    private readonly List<IAlbaHost> _hosts = [];

    /// <summary>An image name no engine has.</summary>
    private const string MissingImage = "localhost/meshstead-golden-missing:none";

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) await host.DisposeAsync();
        await podman.RemoveAllAsync(_prefix);
    }

    [Fact]
    public async Task first_command()
    {
        var key = Person("<p-person>");
        var host = await HostAsync();

        _log.Section("the first command in a person's workspace");
        (await Run(host, key, "echo hi")).Stdout.ShouldBe("hi\n");

        await GoldenAsync(nameof(first_command));
    }

    [Fact]
    public async Task image_missing()
    {
        var key = Person("<p-person>");
        var host = await HostAsync(configure: b => b.Configuration.AddInMemoryCollection([new("Sandbox:Image", MissingImage)]));

        _log.Section("the first command, with the configured image missing");
        var response = await Post(host, key, "echo never");
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);

        await GoldenAsync(nameof(image_missing));
        var runner = Runner(host);
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, key))).ShouldBeFalse("a volume was left behind");
        Directory.Exists(runner.Placement.HostFolder(key)).ShouldBeFalse("a socket folder was left behind");
        runner.Egress.IsListening(key).ShouldBeFalse();
    }

    [Fact]
    public async Task idle_sleep()
    {
        var key = Person("<p-person>");
        var host = await HostAsync();
        (await Run(host, key, "echo hi")).ExitCode.ShouldBe(0);

        _log.Section("an idle pass past the idle time");
        var slept = await IdlePassAsync(host);

        await GoldenAsync(nameof(idle_sleep));
        slept.ShouldBe(1);
        (await InspectAsync(key)).State.Running.ShouldBeFalse("control: the machine went to sleep");
    }

    [Fact]
    public async Task wake()
    {
        var key = Person("<p-person>");
        var host = await HostAsync();
        (await Run(host, key, "echo hi")).ExitCode.ShouldBe(0);
        (await IdlePassAsync(host)).ShouldBe(1);
        var asleep = (await InspectAsync(key)).ID;

        _log.Section("a command wakes the sleeping machine");
        (await Run(host, key, "echo again")).Stdout.ShouldBe("again\n");
        _log.Section("the next command, in the running machine");
        (await Run(host, key, "echo third")).Stdout.ShouldBe("third\n");

        await GoldenAsync(nameof(wake));
        (await InspectAsync(key)).ID.ShouldBe(asleep, "control: the machine was woken, not replaced");
    }

    [Fact]
    public async Task restore()
    {
        var key = Person("<p-person>");
        var checkpoint = CheckpointId.ForTurn(Guid.NewGuid());
        _log.Literal(checkpoint, "<checkpoint>");
        var host = await HostAsync();
        (await Run(host, key, "echo a > f")).ExitCode.ShouldBe(0);
        var machine = (await InspectAsync(key)).ID;

        _log.Section("a command that asks for a checkpoint");
        (await Run(host, key, "echo b > f", checkpoint)).Checkpoint.ShouldBe(CheckpointState.Created);
        _log.Section("the checkpoint restored, the machine kept");
        (await PodmanFixture.Client(host).PostAsync($"/v1/workspaces/{key}/checkpoints/{checkpoint}/restore", null)).StatusCode
            .ShouldBe(HttpStatusCode.NoContent);
        _log.Section("the next command");
        (await Run(host, key, "cat f")).Stdout.ShouldBe("a\n");

        await GoldenAsync(nameof(restore));
        (await InspectAsync(key)).ID.ShouldBe(machine, "control: the kept machine was stopped and woken, not replaced");
    }

    [Fact]
    public async Task delete()
    {
        var key = Person("<p-person>");
        var host = await HostAsync();
        (await Run(host, key, "echo a > f")).ExitCode.ShouldBe(0);

        _log.Section("the workspace deleted");
        (await PodmanFixture.Client(host).DeleteAsync($"/v1/workspaces/{key}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await GoldenAsync(nameof(delete));
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, key))).ShouldBeFalse();
        (await VolumeExists(SandboxNames.CheckpointVolume(_prefix, key))).ShouldBeFalse();
        (await ContainerExists(SandboxNames.Container(_prefix, key))).ShouldBeFalse();
    }

    [Fact]
    public async Task heal()
    {
        var key = Person("<p-person>");
        // The machine stops right after it was made, before its command runs: the command's exec cannot be made, and the machine is
        // replaced once (the heal), with the command run in the new one.
        var dies = new DiesOnceAfterStart(podman, SandboxNames.Container(_prefix, key));
        var host = await HostAsync(configure: b => b.Services.Replace(ServiceDescriptor.Singleton<IRunnerDelays>(dies)));

        _log.Section("the first command, whose new machine stops before the command runs");
        (await Run(host, key, "echo healed")).Stdout.ShouldBe("healed\n");

        await GoldenAsync(nameof(heal));
        dies.Died.ShouldBeTrue("control: the machine was stopped under the command");
        (await InspectAsync(key)).ID.ShouldNotBe(dies.FirstId, "control: the machine was replaced");
    }

    [Fact]
    public async Task start_pass()
    {
        // The engine lists the three containers in the order they were made (sqlite; see the class), and the start pass looks at them in
        // that order: the kept machine, then the mismatched one, then the created-only one.
        var kept = Person("<p-kept>");
        var mismatched = Person("<p-mismatched>");
        var createdOnly = Person("<p-created-only>");
        var folder = SandboxEgressArgs.NewFolder();
        // An earlier start of the same service (the same network folder) leaves a kept machine running.
        await using (var earlier = await podman.StartHostAsync(_prefix, egressFolder: folder))
            (await Run(earlier, kept, "echo a > f")).ExitCode.ShouldBe(0);
        // Beside it: a running workspace container whose flags are not the seal's, and one only created.
        await StartedAsync(await LabelledAsync(mismatched));
        await LabelledAsync(createdOnly);

        // The start pass is what the service does as it starts.
        var host = await HostAsync(folder);
        var keptStopped = (await InspectAsync(kept)).State.Running == false;

        _log.Section("the kept machine's next command");
        (await Run(host, kept, "cat f")).Stdout.ShouldBe("a\n");
        await GoldenAsync(nameof(start_pass));
        keptStopped.ShouldBeTrue("control: the kept machine was stopped and kept");
        (await ContainerExists(SandboxNames.Container(_prefix, mismatched))).ShouldBeFalse("control: the mismatched one was removed");
        (await ContainerExists(SandboxNames.Container(_prefix, createdOnly))).ShouldBeFalse("control: the created-only one was removed");
    }

    [Fact]
    public async Task scratch_run()
    {
        var run = Scratch("<s-run>");
        var stray = Scratch("<s-stray>");
        var host = await HostAsync();

        _log.Section("a scratch run, gone with its run");
        (await Run(host, run, "echo hi")).Stdout.ShouldBe("hi\n");
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, run))).ShouldBeFalse("control: the scratch workspace went with its run");

        // A scratch workspace's volume with no container (a write whose run never came): the idle pass sweeps it.
        await podman.Docker.Volumes.CreateAsync(new VolumesCreateParameters
        {
            Name = SandboxNames.WorkspaceVolume(_prefix, stray),
            Labels = new Dictionary<string, string> { [SealFlags.OwnerLabel] = _prefix, [SealFlags.WorkspaceLabel] = stray },
        });
        _log.Section("an idle pass sweeps a stray scratch volume");
        var reaped = await IdlePassAsync(host);

        await GoldenAsync(nameof(scratch_run));
        reaped.ShouldBe(0, "a stray volume is no machine");
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, stray))).ShouldBeFalse("control: the stray volume was swept");
    }

    // ---- the golden ------------------------------------------------------------------------------------------------

    private static string GoldenPath(string scenario) =>
        Path.Combine(PodmanFixture.RepoRoot(), "tests", "Meshstead.Sandbox.Containers.Tests", "Seal", "Golden", scenario + ".txt");

    private Task GoldenAsync(string scenario)
    {
        var actual = _log.Text();
        var path = GoldenPath(scenario);
        // A checkout that turned the golden's line ends into CRLF still compares.
        var expected = File.Exists(path) ? File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal) : null;
        if (expected == actual) return Task.CompletedTask;
        var written = Path.Combine(AppContext.BaseDirectory, "golden-actual", scenario + ".txt");
        Directory.CreateDirectory(Path.GetDirectoryName(written)!);
        File.WriteAllText(written, actual);
        throw new Xunit.Sdk.XunitException(expected is null
            ? $"No golden at {path}. What this run recorded is in {written}:\n{actual}"
            : $"The engine calls differ from {path} at {FirstDifference(expected, actual)}. What this run recorded is in {written}:\n{actual}");
    }

    private static string FirstDifference(string expected, string actual)
    {
        var e = expected.TrimEnd('\n').Split('\n');
        var a = actual.TrimEnd('\n').Split('\n');
        for (var i = 0; i < Math.Max(e.Length, a.Length); i++)
        {
            var want = i < e.Length ? e[i] : "(nothing)";
            var got = i < a.Length ? a[i] : "(nothing)";
            if (want != got) return $"line {i + 1}:\n  golden:   {want}\n  recorded: {got}";
        }
        return "(no line differs; line endings?)";
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private string Person(string alias)
    {
        var key = PodmanFixture.NewPrivateKey();
        _log.Alias(key, alias);
        return key;
    }

    private string Scratch(string alias)
    {
        var key = PodmanFixture.NewKey("scratch");
        _log.Alias(key, alias);
        return key;
    }

    /// <summary>The service as deployed, with the recording client in place of the engine's and the clock that holds the idle reaper's timer.</summary>
    private async Task<IAlbaHost> HostAsync(string folder = null, Action<WebApplicationBuilder> configure = null)
    {
        if (!await CpuControllerDelegatedAsync(podman.Endpoint))
            throw new InvalidOperationException(NoCpuController);
        if (_hosts.Count == 0) _log.Section("the service starts");
        var recording = new RecordingDockerClient(podman.Docker, _log);
        var host = await podman.StartHostAsync(_prefix, b =>
        {
            b.Services.Replace(ServiceDescriptor.Singleton<IDockerClient>(recording));
            b.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            configure?.Invoke(b);
        }, folder);
        _hosts.Add(host);
        return host;
    }

    public const string NoCpuController =
        "These goldens need the cpu cgroup controller delegated to the user Podman runs as, as on the test host: without it every machine is " +
        "made with no CPU limit (cpus=0) and every create differs. Delegate it (a systemd drop-in for user@.service with Delegate=memory pids cpu, " +
        "then log that user in again) or run these tests where it is.";

    /// <summary>
    /// Whether Podman's own info (<c>libpod/info</c>, asked here directly, outside the service and its recording) lists the cpu controller
    /// among the user's delegated ones: what makes the service give each machine a CPU limit.
    /// </summary>
    private static async Task<bool> CpuControllerDelegatedAsync(string endpoint)
    {
        var socket = new Uri(endpoint).LocalPath;
        using var http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
                await s.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(socket), ct);
                return new System.Net.Sockets.NetworkStream(s, ownsSocket: true);
            },
        }) { BaseAddress = new Uri("http://engine") };
        using var info = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("/v4.0.0/libpod/info"));
        return info.RootElement.GetProperty("host").TryGetProperty("cgroupControllers", out var controllers)
            && controllers.EnumerateArray().Any(c => c.GetString() == "cpu");
    }

    private static ContainerSandboxRunner Runner(IAlbaHost host) => host.Services.GetRequiredService<ContainerSandboxRunner>();

    /// <summary>An idle pass past every workspace's idle time; how many machines it put to sleep or removed.</summary>
    private async Task<int> IdlePassAsync(IAlbaHost host)
    {
        _clock.Advance(TimeSpan.FromSeconds(host.Services.GetRequiredService<IOptions<SandboxSettings>>().Value.IdleSeconds + 1));
        return await Runner(host).Machines.ReapIdleAsync(CancellationToken.None);
    }

    private static Task<HttpResponseMessage> Post(IAlbaHost host, string key, string command, string checkpoint = null) =>
        PodmanFixture.Client(host).PostAsJsonAsync($"/v1/workspaces/{key}/runs", new RunRequest(command, null, 60, checkpoint));

    private static async Task<RunResult> Run(IAlbaHost host, string key, string command, string checkpoint = null)
    {
        using var response = await Post(host, key, command, checkpoint);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<RunResult>();
        result.ExitCode.ShouldBe(0, result.Stderr);
        return result;
    }

    private Task<ContainerInspectResponse> InspectAsync(string key) => podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key));

    private async Task<bool> ContainerExists(string name)
    {
        try
        {
            await podman.Docker.Containers.InspectContainerAsync(name);
            return true;
        }
        catch (DockerContainerNotFoundException)
        {
            return false;
        }
    }

    private async Task<bool> VolumeExists(string name)
    {
        try
        {
            await podman.Docker.Volumes.InspectAsync(name);
            return true;
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>A container labelled as the key's workspace container, made outside the service with none of the seal's flags.</summary>
    private async Task<string> LabelledAsync(string key) =>
        (await podman.Docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = SandboxNames.Container(_prefix, key),
            Image = PodmanFixture.Image,
            Cmd = ["tail", "-f", "/dev/null"],
            Labels = new Dictionary<string, string>
            {
                [SealFlags.OwnerLabel] = _prefix, [SealFlags.RoleLabel] = SealFlags.WorkspaceRole, [SealFlags.WorkspaceLabel] = key,
            },
            HostConfig = new HostConfig { NetworkMode = "none", Init = true },
        })).ID;

    private async Task StartedAsync(string id) => await podman.Docker.Containers.StartContainerAsync(id, new ContainerStartParameters());

    /// <summary>
    /// The wall clock stands still until a scenario moves it (as <see cref="ManualTimeProvider"/>), and the idle reaper's periodic timer
    /// (<see cref="IdleReaper.Interval"/>) never fires: every other timer (each call's own bound) is the system's.
    /// </summary>
    private sealed class GoldenClock : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

        public void Advance(TimeSpan by) { lock (_gate) _now += by; }

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period) =>
            period == IdleReaper.Interval && dueTime == IdleReaper.Interval ? new Never() : base.CreateTimer(callback, state, dueTime, period);

        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Kills the named container once, right after the service first starts it and before a command can run in it.</summary>
    private sealed class DiesOnceAfterStart(PodmanFixture podman, string name) : IRunnerDelays
    {
        private int _done;

        public bool Died { get; private set; }
        public string FirstId { get; private set; }

        public Task BeforeContainerReadyAsync() => Task.CompletedTask;
        public Task BeforeSnapshotAsync() => Task.CompletedTask;

        public async Task AfterContainerStartAsync()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            var inspect = await podman.Docker.Containers.InspectContainerAsync(name);
            FirstId = inspect.ID;
            await podman.Docker.Containers.KillContainerAsync(inspect.ID, new ContainerKillParameters { Signal = "KILL" });
            for (var attempt = 0; attempt < 100; attempt++)
            {
                if ((await podman.Docker.Containers.InspectContainerAsync(inspect.ID)).State?.Running != true)
                {
                    Died = true;
                    return;
                }
                await Task.Delay(100);
            }
            throw new TimeoutException("The machine did not stop.");
        }
    }

    private static string SharedFolder(string endpoint) => Path.GetDirectoryName(new Uri(endpoint).LocalPath)!;
}
