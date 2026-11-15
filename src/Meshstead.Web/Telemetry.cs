using System.Diagnostics;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Meshstead.Web;

/// <summary>
/// OpenTelemetry for Wolverine, Marten and ASP.NET Core (README, "Observability"). The spans and metrics are collected in
/// the process always, and sent over OTLP only when <see cref="EndpointKey"/> is set: without it nothing leaves the process.
/// Logs are not sent (the exporter is added per signal, never with <c>UseOtlpExporter</c>, which would send them too).
/// What is sent is ids, message type and route names, timings and outcomes. Never a message's text, a model's input or
/// output, a tool's result or an exception's message: Wolverine's spans keep only the exception's type
/// (<c>RecordExceptionsOnSpans</c>, set in Program), and the request spans drop the path, query and user agent below.
/// Outgoing HTTP calls are neither traced nor sent a trace context.
/// </summary>
public static class Telemetry
{
    /// <summary>The standard OTLP setting (an environment variable, read through configuration). Unset or blank: no export.</summary>
    public const string EndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
    public const string ServiceNameKey = "OTEL_SERVICE_NAME";
    public const string DefaultServiceName = "meshstead";

    /// <summary>Wolverine's ActivitySource (WolverineFx 6.64, <c>WolverineTracing</c>).</summary>
    public const string WolverineSource = "Wolverine";
    /// <summary>
    /// Wolverine's Meter is <c>"Wolverine:" + ServiceName</c>, and the service name follows the application assembly, so
    /// the wildcard keeps it matched whatever that name is.
    /// </summary>
    public const string WolverineMeters = "Wolverine:*";
    /// <summary>Marten's ActivitySource (<c>MartenTracing</c>) and Meter (<c>OpenTelemetryOptions</c>), both "Marten" in Marten 9.59.</summary>
    public const string MartenSource = "Marten";

    public static bool Exports(IConfiguration config) => !string.IsNullOrWhiteSpace(config[EndpointKey]);

    public static IServiceCollection AddMeshsteadTelemetry(this IServiceCollection services, IConfiguration config)
    {
        // With tracing on, model calls and web_fetch run inside a span, and HttpClient would send that span's trace context
        // (a traceparent header) to the provider or page. Nothing outside reads our traces: send none, to anyone. The app
        // also turns HttpClient's propagation off from process start (System.Net.Http.EnableActivityPropagation in the
        // csproj), which holds for a handler built before this runs; this covers a host whose process does not (a test host).
        DistributedContextPropagator.Current = DistributedContextPropagator.CreateNoOutputPropagator();

        var exports = Exports(config);
        if (exports) services.AddHostedService<FlushOnStop>();
        services.AddOpenTelemetry()
            // OTEL_SERVICE_NAME wins when set; a service name added here would override it.
            .ConfigureResource(r => { if (string.IsNullOrWhiteSpace(config[ServiceNameKey])) r.AddService(DefaultServiceName); })
            .WithTracing(t =>
            {
                t.AddSource(WolverineSource, MartenSource)
                    .AddAspNetCoreInstrumentation(o => o.EnrichWithHttpRequest = (activity, _) => ForgetRequestDetail(activity));
                if (exports) t.AddOtlpExporter();
            })
            .WithMetrics(m =>
            {
                m.AddMeter(WolverineMeters, MartenSource).AddAspNetCoreInstrumentation();
                if (exports) m.AddOtlpExporter();
            });
        return services;
    }

    /// <summary>How long stopping waits for each of the last span and metric exports.</summary>
    public static readonly TimeSpan FlushLimit = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Sends what is left when the host stops, waiting at most <see cref="FlushLimit"/> for traces and again for metrics.
    /// Left to themselves the providers wait up to 5 s each when they are disposed, and an export to a collector that is down
    /// retries for up to 10 s, so a host whose collector is down would take about 10 s longer to stop: as long as Docker
    /// waits before it kills the container. Registered before Wolverine and Marten, so it stops after them (hosted services
    /// stop in reverse order) and their last spans are in what is sent. Shutting down a second time does nothing.
    /// </summary>
    internal sealed class FlushOnStop(TracerProvider traces, MeterProvider metrics) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        // Deliberately blocks the stopping thread, for at most twice FlushLimit, and does not watch the token: the limit is the bound.
        public Task StopAsync(CancellationToken cancellationToken)
        {
            var limit = (int)FlushLimit.TotalMilliseconds;
            traces.Shutdown(limit);
            metrics.Shutdown(limit);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A request's span keeps its method, route template (<c>http.route</c>) and status. Its path is dropped (it holds ids,
    /// provider names and rule handles), and so are its query and the browser's user agent.
    /// </summary>
    private static void ForgetRequestDetail(Activity activity)
    {
        activity.SetTag("url.path", null);
        activity.SetTag("url.query", null);
        activity.SetTag("user_agent.original", null);
    }
}
