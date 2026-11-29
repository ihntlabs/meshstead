using System.Net.Http.Headers;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests;

[CollectionDefinition("podman")]
public sealed class PodmanCollection : ICollectionFixture<PodmanFixture>;

/// <summary>
/// Real rootless Podman for the seal suite. Builds the runtime image once; hands out runners and API hosts whose prefix
/// is <c>mstest-&lt;8 hex&gt;</c>, so nothing here touches a real install's containers or volumes on the same machine;
/// removes every container and volume of those prefixes at the end. Without Podman, every test in the collection fails.
/// </summary>
public sealed class PodmanFixture : IAsyncLifetime
{
    /// <summary>Content-addressed: the same for every worktree with the same build context (see <see cref="SandboxImageBuild"/>).</summary>
    public static readonly string Image = SandboxImageBuild.Tag(Path.Combine(RepoRoot(), "deploy"));
    public const string Token = "podman-test-token-0123456789abcdef0123456789";
    public const string NoPodman =
        "These tests need rootless Podman. Install it (Debian/Ubuntu: sudo apt install podman uidmap passt), then: systemctl --user enable --now podman.socket. On WSL, systemd must be on ([boot] systemd=true in /etc/wsl.conf).";

    private readonly List<string> _prefixes = [];

    public string Endpoint { get; private set; } = "";
    public DockerClient Docker { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Endpoint = FindSocket() ?? throw new InvalidOperationException(NoPodman);
        Docker = new DockerClientBuilder().WithEndpoint(new Uri(Endpoint)).WithTimeout(Timeout.InfiniteTimeSpan).Build();
        try
        {
            await Docker.System.PingAsync();
        }
        catch (Exception e)
        {
            throw new InvalidOperationException(NoPodman, e);
        }
        await SandboxImageBuild.EnsureAsync(Docker, Path.Combine(RepoRoot(), "deploy"));
    }

    public async ValueTask DisposeAsync()
    {
        if (Docker is null) return;
        foreach (var prefix in _prefixes.ToArray()) await RemoveAllAsync(prefix);
        Docker.Dispose();
    }

    /// <summary>A prefix of this run's own: <c>mstest-&lt;8 hex&gt;</c>.</summary>
    public string NewPrefix()
    {
        var prefix = "mstest-" + Guid.NewGuid().ToString("N")[..8];
        lock (_prefixes) _prefixes.Add(prefix);
        return prefix;
    }

    public SandboxSettings Settings(string prefix) => new()
    {
        Token = Token,
        Image = Image,
        Prefix = prefix,
    };

    /// <summary>The container backend's own settings: this machine's engine, and no folder of Podman's of its own.</summary>
    public ContainerSettings Container() => new() { Endpoint = Endpoint };

    /// <summary>
    /// A runner with its startup checks run against the real engine, and its own workspace network sockets: in a fresh folder
    /// of their own unless <paramref name="configure"/> names one, swept as the service's start sweeps it, with a core nothing
    /// listens on unless it names one.
    /// </summary>
    internal async Task<ContainerSandboxRunner> StartRunnerAsync(string prefix, IRunnerDelays? delays = null, IDockerClient? docker = null,
        TimeProvider? time = null, Action<SandboxSettings>? configure = null, ILogger<ContainerSandboxRunner>? log = null,
        Action<ContainerSettings>? configureContainer = null)
    {
        var configured = Settings(prefix);
        configured.EgressDirectory = SandboxEgressArgs.NewFolder();
        configured.EgressToken = SandboxEgressArgs.Token;
        configured.EgressCore = "127.0.0.1:9";
        configure?.Invoke(configured);
        var container = Container();
        configureContainer?.Invoke(container);
        var settings = Options.Create(configured);
        var containerOptions = Options.Create(container);
        var egress = new EgressSockets(settings, new ContainerEgressPlacement(settings.Value), time ?? TimeProvider.System, NullLogger<EgressSockets>.Instance);
        await egress.StartAsync(CancellationToken.None);
        var runner = new ContainerSandboxRunner(docker ?? Docker, settings, containerOptions, new PodmanEngineInfo(containerOptions), egress, delays ?? new NoRunnerDelays(),
            time ?? TimeProvider.System, log ?? NullLogger<ContainerSandboxRunner>.Instance);
        await runner.StartAsync(CancellationToken.None);
        return runner;
    }

    /// <summary>The sandbox service as it is deployed (the public host builder), on this machine's Podman; in <paramref name="egressFolder"/>, a restart of a service that used it.</summary>
    public Task<IAlbaHost> StartHostAsync(string prefix, Action<WebApplicationBuilder>? configure = null, string? egressFolder = null)
    {
        var builder = SandboxHost.CreateBuilder(
            [$"--Sandbox:Token={Token}", $"--Sandbox:Backend={SandboxSettings.BackendContainers}", $"--Sandbox:Endpoint={Endpoint}", $"--Sandbox:Image={Image}", $"--Sandbox:Prefix={prefix}",
                .. SandboxEgressArgs.For(folder: egressFolder)]);
        builder.Logging.ClearProviders();
        configure?.Invoke(builder);
        return AlbaHost.For(builder, SandboxHost.Configure);
    }

    public static HttpClient Client(IAlbaHost host)
    {
        var client = host.Server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    /// <summary>Removes every container and volume whose name starts with the prefix.</summary>
    public async Task RemoveAllAsync(string prefix)
    {
        var containers = await Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        foreach (var c in containers.Where(c => c.Names.Any(n => n.TrimStart('/').StartsWith(prefix + "-", StringComparison.Ordinal))))
            try { await Docker.Containers.RemoveContainerAsync(c.ID, new ContainerRemoveParameters { Force = true }); }
            catch (DockerContainerNotFoundException) { }
        var volumes = await Docker.Volumes.ListAsync(new VolumesListParameters());
        foreach (var v in (volumes.Volumes ?? []).Where(v => v.Name.StartsWith(prefix + "-", StringComparison.Ordinal)))
            try { await Docker.Volumes.RemoveAsync(v.Name, force: true); }
            catch (DockerApiException) { }
    }

    /// <summary>Runs a shell command in the workspace through the runner, with the API's own run argv.</summary>
    internal static Task<RunResult> Bash(ISandboxRunner runner, string key, string command, int seconds = 30, string? stdin = null, CancellationToken ct = default) =>
        runner.RunAsync(new RunSpec(key, ["bash", "--noprofile", "--norc", "-c", command], stdin, TimeSpan.FromSeconds(seconds), SandboxLimits.MaxOutputBytes, null), ct);

    /// <summary>A shared room's workspace key (<c>r-</c>): today's flags, no sudo.</summary>
    public static string NewKey() => WorkspaceKey.ForRoom(Guid.NewGuid());

    /// <summary>A person's own workspace key (<c>p-</c>): the private profile, with sudo.</summary>
    public static string NewPrivateKey() => WorkspaceKey.ForPerson(Guid.NewGuid(), "agent");

    /// <summary>A key of the kind named: <c>shared</c> or <c>roommachine</c> (a room's key), <c>scratch</c>, <c>private</c> or <c>machine</c> (a private key); the container flag is the caller's to set.</summary>
    public static string NewKey(string kind) => kind switch
    {
        "shared" or "roommachine" => NewKey(),
        "scratch" => WorkspaceKey.ForScratch(Guid.NewGuid()),
        "private" or "machine" => NewPrivateKey(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static string? FindSocket()
    {
        var configured = Environment.GetEnvironmentVariable("MESHSTEAD_TEST_PODMAN");
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrWhiteSpace(runtime)) return null;
        var path = Path.Combine(runtime, "podman", "podman.sock");
        return File.Exists(path) ? "unix://" + path : null;
    }

    public static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
