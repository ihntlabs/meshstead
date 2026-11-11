using Microsoft.Extensions.DependencyInjection.Extensions;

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
            .ValidateOnStart();
        builder.Services.TryAddSingleton(TimeProvider.System);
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

    // Task 3 registers the Podman runner here, with its engine checks (and Task 4 the idle reaper).
    private static void AddEngineRunner(WebApplicationBuilder builder) { }
}
