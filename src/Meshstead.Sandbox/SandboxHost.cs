using Docker.DotNet;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Containers;
using Meshstead.Sandbox.MicroVm;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

public static class SandboxHost
{
    /// <summary>Kestrel's body limit: above the worst JSON escaping (<c>\u00XX</c>, 6 characters a byte) of the largest text.</summary>
    internal const long MaxRequestBodyBytes = 8 * 1024 * 1024;

    public static WebApplicationBuilder CreateBuilder(string[] args) => CreateBuilder(args, new MicroVmDoctor(new MicroVmHost()).CheckAsync);

    /// <summary>
    /// The service as deployed, with <paramref name="doctor"/> deciding whether microVMs can run here (<see cref="BackendSelection"/>):
    /// asked once, here, before anything is built, and only when <c>Sandbox:Backend</c> wants microVMs. <c>microvm</c> with a failing
    /// check throws its sentence, which ends the start, and so does <c>auto</c> where the sandbox has <c>/dev/kvm</c>.
    /// </summary>
    internal static WebApplicationBuilder CreateBuilder(string[] args, Func<SandboxSettings, CancellationToken, Task<string?>> doctor)
    {
        BackendChoice? chosen = null;
        return CreateBuilder(args, builder => AddRunner(builder, chosen!), settings =>
            chosen = BackendSelection.ChooseAsync(settings, doctor, CancellationToken.None).GetAwaiter().GetResult());
    }

    /// <summary>The backend's runner, as the choice names it: the microVM one, the container one, or none.</summary>
    private static void AddRunner(WebApplicationBuilder builder, BackendChoice choice)
    {
        builder.Services.AddSingleton(choice);
        switch (choice.Kind)
        {
            case BackendKind.MicroVm: AddMicroVmRunner(builder); break;
            case BackendKind.Containers: AddEngineRunner(builder); break;
            // No backend: a runner whose status says why, and no engine, idle reaper or backup scheduler. The API refuses every
            // workspace route with the reason (SandboxApi), so nothing is run.
            default: builder.Services.AddSingleton<ISandboxRunner>(new NoBackendRunner(choice.Reason)); break;
        }
    }

    /// <summary>A test host passes its own runner; nothing that needs the engine is registered then.</summary>
    internal static WebApplicationBuilder CreateBuilder(string[] args, Action<WebApplicationBuilder> addRunner) =>
        CreateBuilder(args, addRunner, choose: null);

    private static WebApplicationBuilder CreateBuilder(string[] args, Action<WebApplicationBuilder> addRunner, Func<SandboxSettings, BackendChoice>? choose)
    {
        var builder = WebApplication.CreateBuilder(args);
        // The backend: the choice when there is one (the doctor's), else what the setting says (a test host with its own runner).
        var configured = new SandboxSettings();
        builder.Configuration.GetSection(SandboxSettings.Section).Bind(configured);
        var kind = choose?.Invoke(configured).Kind ?? (configured.IsMicroVm ? BackendKind.MicroVm : BackendKind.Containers);
        builder.Services.AddOptions<SandboxSettings>()
            .Bind(builder.Configuration.GetSection(SandboxSettings.Section))
            .Validate(s => s.Token is { Length: >= SandboxSettings.MinTokenLength },
                $"{SandboxSettings.Section}:{nameof(SandboxSettings.Token)} is required and must be at least {SandboxSettings.MinTokenLength} characters.")
            .Validate(s => s.Backend is not null && (s.IsMicroVm || string.Equals(s.Backend, SandboxSettings.BackendContainers, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.Backend, SandboxSettings.BackendAuto, StringComparison.OrdinalIgnoreCase)),
                $"{SandboxSettings.Section}:{nameof(SandboxSettings.Backend)} must be auto, containers or microvm.")
            .Validate(s => s.ZipBytes >= 1,
                $"{SandboxSettings.Section}:{nameof(SandboxSettings.ZipBytes)} must be at least 1 (it defaults to {Protocol.SandboxLimits.MaxZipBytes}).")
            .ValidateOnStart();
        // The egress settings (EgressSettings) stop the start too, each with a sentence naming it; then each workspace's network socket.
        builder.Services.AddSingleton<IValidateOptions<SandboxSettings>, EgressSettings>();
        builder.Services.TryAddSingleton(TimeProvider.System);
        // Where the sockets are made is the backend's: in each microVM's own folder, or in a folder per key that Podman binds; with no
        // backend, nowhere.
        switch (kind)
        {
            case BackendKind.MicroVm:
                builder.Services.AddSingleton<IValidateOptions<SandboxSettings>, MicroVmSettingsCheck>();
                builder.Services.TryAddSingleton<IEgressPlacement>(sp => new VmEgressPlacement(sp.GetRequiredService<IOptions<SandboxSettings>>().Value));
                break;
            case BackendKind.Containers:
                builder.Services.TryAddSingleton<IEgressPlacement>(sp => new ContainerEgressPlacement(sp.GetRequiredService<IOptions<SandboxSettings>>().Value));
                break;
            default:
                builder.Services.TryAddSingleton<IEgressPlacement>(sp => new NoEgressPlacement(sp.GetRequiredService<IOptions<SandboxSettings>>().Value));
                break;
        }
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
        // The engine's settings are bound and checked here and nowhere else: the endpoint, and the egress folder against the Podman folder.
        services.AddOptions<ContainerSettings>().Bind(builder.Configuration.GetSection(SandboxSettings.Section));
        services.AddSingleton<IValidateOptions<SandboxSettings>, ContainerSettingsCheck>();
        services.TryAddSingleton<IEngineInfo, PodmanEngineInfo>();
        services.TryAddSingleton<IRunnerDelays, NoRunnerDelays>();
        services.TryAddSingleton<IDockerClient>(sp => new DockerClientBuilder()
            .WithEndpoint(new Uri(sp.GetRequiredService<IOptions<ContainerSettings>>().Value.Endpoint))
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

    /// <summary>
    /// The microVM runner, its startup checks and the idle reaper; no engine is made or asked. A test may replace
    /// <see cref="IMicroVmHost"/> (the KVM and bounds checks, and the VMM launcher) or <see cref="IRunnerDelays"/> after this has run.
    /// </summary>
    private static void AddMicroVmRunner(WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.TryAddSingleton<IMicroVmHost, MicroVmHost>();
        services.TryAddSingleton<IRunnerDelays, NoRunnerDelays>();
        services.AddSingleton<MicroVmSandboxRunner>();
        services.AddSingleton<SandboxRunner>(sp => sp.GetRequiredService<MicroVmSandboxRunner>());
        services.AddSingleton<ISandboxRunner>(sp => sp.GetRequiredService<MicroVmSandboxRunner>());
        // The runner's StartAsync is the KVM and bounds check: the host does not start where a machine could run unbounded.
        services.AddHostedService(sp => sp.GetRequiredService<MicroVmSandboxRunner>());
        services.AddHostedService<IdleReaper>();
        // After the runner: the nightly workspace backups use the backend its start made.
        services.AddHostedService<BackupScheduler>();
    }

    /// <summary>The microVM backend's settings (<see cref="MicroVmSettings"/>), each a sentence that stops the start.</summary>
    /// <summary>The workspace backups' settings out of range, each as a sentence.</summary>
    internal static IEnumerable<string> BackupProblems(SandboxSettings s)
    {
        if (s.BackupHour is < 0 or > 23) yield return "Sandbox:BackupHour must be an hour from 0 to 23.";
        if (s.BackupSeconds is < 1 or > 3600) yield return "Sandbox:BackupSeconds must be from 1 to 3600.";
        if (s.BackupDays is < 1 or > 365) yield return "Sandbox:BackupDays must be from 1 to 365.";
    }

    private sealed class MicroVmSettingsCheck : IValidateOptions<SandboxSettings>
    {
        public ValidateOptionsResult Validate(string? name, SandboxSettings settings)
        {
            // The backup settings stop the start when wrong; they are not the doctor's checks, so a wrong one never turns auto into containers.
            var wrong = MicroVmSettings.Problems(settings).Concat(BackupProblems(settings)).ToList();
            return wrong.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(wrong);
        }
    }
}
