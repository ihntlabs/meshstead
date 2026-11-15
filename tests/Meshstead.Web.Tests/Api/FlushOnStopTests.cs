using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <see cref="Telemetry.FlushOnStop"/> on its own, with real providers: stopping it shuts the tracer provider and the meter
/// provider down, each with no more than <see cref="Telemetry.FlushLimit"/> (left to their disposal they wait up to 5 s each,
/// behind an exporter that retries for 10 s). The host-level test in TelemetryEndpointHostTests is the end-to-end check.
/// </summary>
public class FlushOnStopTests
{
    [Fact]
    public async Task stopping_shuts_both_providers_down_within_the_flush_limit()
    {
        var traces = new ShutdownProbe();
        var metrics = new ShutdownLimitReader();
        using var tracerProvider = Sdk.CreateTracerProviderBuilder().AddProcessor(traces).Build();
        using var meterProvider = Sdk.CreateMeterProviderBuilder().AddReader(metrics).Build();

        await new Telemetry.FlushOnStop(tracerProvider, meterProvider).StopAsync(CancellationToken.None);

        var limit = (int)Telemetry.FlushLimit.TotalMilliseconds;
        traces.ShutdownLimit.ShouldNotBeNull("stopping shuts the tracer provider down");
        traces.ShutdownLimit.Value.ShouldBeInRange(0, limit, "the tracer provider's shutdown is held to the flush limit");
        metrics.ShutdownLimit.ShouldNotBeNull("stopping shuts the meter provider down");
        metrics.ShutdownLimit.Value.ShouldBeInRange(0, limit, "the meter provider's shutdown is held to the flush limit");
    }
}
