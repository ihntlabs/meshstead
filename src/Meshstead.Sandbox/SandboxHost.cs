using Docker.DotNet;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Containers;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

public static class SandboxHost
{
    /// <summary>Kestrel's body limit: above the worst JSON escaping (<c>\u00XX</c>, 6 characters a byte) of the largest text.</summary>
    internal const long MaxRequestBodyBytes = 8 * 1024 * 1024;

    public static WebApplicationBuilder CreateBuilder(string[] args) => CreateBuilder(args, AddEngineRunner);

    /// <summary>A test host passes its own runner; nothing that needs the engine is registered then.</summary>
    internal static WebApplicationBuilder CreateBuilder(string[] args, Action<WebApplicationBuilder> addRunner)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddOptions<SandboxSettings>()
            .Bind(builder.Configuration.GetSection(SandboxSettings.Section))
            .Validate(s => s.Token is { Length: >= SandboxSettings.MinTokenLength },
                $"{SandboxSettings.Section}:{nameof(SandboxSettings.Token)} is required and must be at least {SandboxSettings.MinTokenLength} characters.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Endpoint),
                $"{SandboxSettings.Section}:{nameof(SandboxSettings.Endpoint)} is required: the engine's API socket, e.g. unix:///run/podman/podman.sock.")
            .Validate(s => s.ZipBytes >= 1,
                $"{SandboxSettings.Section}:{nameof(SandboxSettings.ZipBytes)} must be at least 1 (it defaults to {Protocol.SandboxLimits.MaxZipBytes}).")
            .ValidateOnStart();
        // The egress settings (EgressSettings) stop the start too, each with a sentence naming it; then each workspace's network socket.
        builder.Services.AddSingleton<IValidateOptions<SandboxSettings>, EgressSettings>();
        builder.Services.TryAddSingleton(TimeProvider.System);
        // Where the sockets are made is the backend's (containers, today the only one).
        builder.Services.TryAddSingleton<IEgressPlacement>(sp => new ContainerEgressPlacement(sp.GetRequiredService<IOptions<SandboxSettings>>().Value));
        builder.Services.AddSingleton(sp => new EgressSockets(sp.GetRequiredService<IOptions<SandboxSettings>>(), sp.GetRequiredService<IEgressPlacement>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<EgressSockets>>()));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<EgressSockets>());
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = MaxRequestBodyBytes);
        // The request line carries the file path in its query; the service logs workspace keys, sizes and exit codes only.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        addRunner(builder);
        return builder;
    }

    public static void Configure(WebApplication app)
    {
        if (!app.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ISandboxRunner)))
            throw new InvalidOperationException("No sandbox runner is registered.");
        app.UseSandboxToken();
        app.MapGet("/health", () => "ok");
        SandboxApi.Map(app);
    }

    /// <summary>
    /// The Podman runner, its engine, its startup checks and the idle reaper. Registered only here, so a
    /// test host with its own runner needs no engine. A test may replace <see cref="IEngineInfo"/> or
    /// <see cref="IRunnerDelays"/> after this has run.
    /// </summary>
    private static void AddEngineRunner(WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.TryAddSingleton<IEngineInfo, PodmanEngineInfo>();
        services.TryAddSingleton<IRunnerDelays, NoRunnerDelays>();
        services.TryAddSingleton<IDockerClient>(sp => new DockerClientBuilder()
            .WithEndpoint(new Uri(sp.GetRequiredService<IOptions<SandboxSettings>>().Value.Endpoint))
            // A command runs for minutes; each call is bounded by its own token, not by an HTTP timeout.
            .WithTimeout(Timeout.InfiniteTimeSpan)
            .Build());
        services.AddSingleton<ContainerSandboxRunner>();
        services.AddSingleton<SandboxRunner>(sp => sp.GetRequiredService<ContainerSandboxRunner>());
        services.AddSingleton<ISandboxRunner>(sp => sp.GetRequiredService<ContainerSandboxRunner>());
        // The runner's StartAsync is the engine check: the host does not start on anything but rootless Podman.
        services.AddHostedService(sp => sp.GetRequiredService<ContainerSandboxRunner>());
        // After the runner: hosted services start in order, so the engine has been checked when this reaps orphans.
        services.AddHostedService<IdleReaper>();
    }
}
