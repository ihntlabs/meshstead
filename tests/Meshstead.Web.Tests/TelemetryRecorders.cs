using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only: a processor in the host's own tracer provider, beside where an OTLP exporter would sit, so it is handed the
/// spans an exporter would send, as they end, from the sources and sampling the host configured. It keeps them only
/// inside <see cref="Record"/>, so the suite does not hold every span it makes.
/// </summary>
public sealed class SpanRecorder : BaseProcessor<Activity>
{
    private Recording? _recording;

    /// <summary>Starts keeping ended spans; disposing the result stops. One recording at a time.</summary>
    public Recording Record() => _recording = new Recording(this);

    public override void OnEnd(Activity data) => _recording?.Add(data);

    public sealed class Recording(SpanRecorder owner) : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _spans = new();
        private readonly SemaphoreSlim _ended = new(0);

        public IReadOnlyList<Activity> Spans => _spans.ToList();

        internal void Add(Activity span)
        {
            _spans.Enqueue(span);
            _ended.Release();
        }

        /// <summary>
        /// Returns the spans once <paramref name="done"/> holds for them, checked each time a span ends; throws, naming
        /// <paramref name="what"/>, if it does not hold within ten seconds. A span ends a moment after the work it times is
        /// seen as finished (by a tracked session, or by the client of a request), so a test waits for the spans it reads.
        /// </summary>
        public async Task<IReadOnlyList<Activity>> UntilAsync(Func<IReadOnlyList<Activity>, bool> done, string what)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                var spans = Spans;
                if (done(spans)) return spans;
                var left = until - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !await _ended.WaitAsync(left))
                    throw new TimeoutException($"Timed out waiting for {what}; {spans.Count} span(s) ended meanwhile.");
            }
        }

        public void Dispose() => Interlocked.CompareExchange(ref owner._recording, null, this);
    }
}

/// <summary>
/// Test-only: a processor that records when its tracer provider shut it down, and with what time limit (ms; -1 is none).
/// </summary>
public sealed class ShutdownProbe : BaseProcessor<Activity>
{
    public int? ShutdownLimit { get; private set; }

    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        ShutdownLimit = timeoutMilliseconds;
        return true;
    }
}

/// <summary>
/// Test-only: a metric reader that records the time limit its meter provider shut it down with (ms; -1 is none), and exports
/// nothing.
/// </summary>
public sealed class ShutdownLimitReader() : BaseExportingMetricReader(new NoExport())
{
    public int? ShutdownLimit { get; private set; }

    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        ShutdownLimit = timeoutMilliseconds;
        return base.OnShutdown(timeoutMilliseconds);
    }

    private sealed class NoExport : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch) => ExportResult.Success;
    }
}

/// <summary>
/// Test-only: a metric reader in the host's own meter provider. <see cref="Collect"/> reads every instrument the host's
/// configured meters publish, as an exporter would be handed them, and returns each metric's name and its points' tags.
/// </summary>
public sealed class MetricRecorder
{
    private readonly Exporter _exporter = new();
    public MetricReader Reader { get; }

    public MetricRecorder() => Reader = new BaseExportingMetricReader(_exporter);
    public IReadOnlyList<(string Meter, string Name, IReadOnlyList<KeyValuePair<string, object?>> Tags)> Collect()
    {
        _exporter.Clear();
        Reader.Collect();
        return _exporter.Taken;
    }

    private sealed class Exporter : BaseExporter<Metric>
    {
        private readonly Lock _lock = new();
        private List<(string, string, IReadOnlyList<KeyValuePair<string, object?>>)> _taken = [];

        public IReadOnlyList<(string Meter, string Name, IReadOnlyList<KeyValuePair<string, object?>> Tags)> Taken
        { get { lock (_lock) return _taken.ToList(); } }

        public void Clear() { lock (_lock) _taken = []; }
        public override ExportResult Export(in Batch<Metric> batch)
        {
            lock (_lock)
                foreach (var metric in batch)
                    foreach (ref readonly var point in metric.GetMetricPoints())
                    {
                        var tags = new List<KeyValuePair<string, object?>>();
                        foreach (var tag in point.Tags) tags.Add(tag);
                        _taken.Add((metric.MeterName, metric.Name, tags));
                    }
            return ExportResult.Success;
        }
    }
}

/// <summary>
/// Test-only: the HTTP client an OTLP exporter in the fixture's host would send through. It counts what is sent and sends
/// nothing anywhere. The fixture's host has no endpoint configured, so the count must stay zero.
/// </summary>
public sealed class OtlpTrap : HttpMessageHandler
{
    private int _requests;
    public int Requests => Volatile.Read(ref _requests);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requests);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
