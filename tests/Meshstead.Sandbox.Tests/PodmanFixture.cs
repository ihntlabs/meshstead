using System.Formats.Tar;
using System.Net.Http.Headers;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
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
    public const string Image = "localhost/meshstead-sandbox-runtime:test";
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
        await BuildImageAsync();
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
        Endpoint = Endpoint,
        Image = Image,
        Prefix = prefix,
    };

    /// <summary>A runner with its startup checks run against the real engine.</summary>
    internal async Task<PodmanSandboxRunner> StartRunnerAsync(string prefix, IRunnerDelays? delays = null, IDockerClient? docker = null,
        TimeProvider? time = null, Action<SandboxSettings>? configure = null, ILogger<PodmanSandboxRunner>? log = null)
    {
        var configured = Settings(prefix);
        configure?.Invoke(configured);
        var settings = Options.Create(configured);
        var runner = new PodmanSandboxRunner(docker ?? Docker, settings, new PodmanEngineInfo(settings), delays ?? new NoRunnerDelays(),
            time ?? TimeProvider.System, log ?? NullLogger<PodmanSandboxRunner>.Instance);
        await runner.StartAsync(CancellationToken.None);
        return runner;
    }

    /// <summary>The sandbox service as it is deployed (the public host builder), on this machine's Podman.</summary>
    public Task<IAlbaHost> StartHostAsync(string prefix, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = SandboxHost.CreateBuilder(
            [$"--Sandbox:Token={Token}", $"--Sandbox:Endpoint={Endpoint}", $"--Sandbox:Image={Image}", $"--Sandbox:Prefix={prefix}"]);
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
        runner.RunAsync(new RunSpec(key, ["bash", "-lc", command], stdin, TimeSpan.FromSeconds(seconds), SandboxLimits.MaxOutputBytes, null), ct);

    public static string NewKey() => WorkspaceKey.ForRoom(Guid.NewGuid());

    private static string? FindSocket()
    {
        var configured = Environment.GetEnvironmentVariable("MESHSTEAD_TEST_PODMAN");
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrWhiteSpace(runtime)) return null;
        var path = Path.Combine(runtime, "podman", "podman.sock");
        return File.Exists(path) ? "unix://" + path : null;
    }

    /// <summary>Builds deploy/sandbox-runtime.Dockerfile through the engine API (not a CLI), as <see cref="Image"/>.</summary>
    private async Task BuildImageAsync()
    {
        const string dockerfile = "sandbox-runtime.Dockerfile";
        var path = Path.Combine(RepoRoot(), "deploy", dockerfile);
        using var context = new MemoryStream();
        await using (var tar = new TarWriter(context, TarEntryFormat.Pax, leaveOpen: true))
        {
            await tar.WriteEntryAsync(path, dockerfile);
            // The small files the Dockerfile copies in (sudoers, apt and tool settings, the package scripts).
            foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "deploy", "workspace")).Order(StringComparer.Ordinal))
                await tar.WriteEntryAsync(file, "workspace/" + Path.GetFileName(file));
        }
        context.Position = 0;

        var errors = new List<string>();
        var progress = new BuildErrors(errors);
        await Docker.Images.BuildImageFromDockerfileAsync(
            new ImageBuildParameters { Dockerfile = dockerfile, Tags = [Image], Remove = true }, context, null, null, progress);
        var image = await Docker.Images.InspectImageAsync(Image);
        lock (errors)
            if (errors.Count > 0 || image is null)
                throw new InvalidOperationException("Building the sandbox runtime image failed: " + string.Join("; ", errors));
    }

    /// <summary>Synchronous, unlike <see cref="Progress{T}"/>: every error is in the list when the build call returns.</summary>
    private sealed class BuildErrors(List<string> errors) : IProgress<JSONMessage>
    {
        public void Report(JSONMessage value)
        {
            if (value.Error?.Message is { Length: > 0 } message) lock (errors) errors.Add(message);
        }
    }

    public static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
