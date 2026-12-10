using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools.Mcp;

public enum McpHealthStatus
{
    Healthy = 0,
    Degraded = 1,
    Open = 2,
    HalfOpen = 3,
}

public sealed record McpServerHealth(
    McpHealthStatus Status,
    int ConsecutiveTrips,
    int RecentFailures,
    DateTimeOffset? NextRetryAt,
    string? LastError,
    DateTimeOffset? LastSuccessAt)
{
    public static readonly McpServerHealth Healthy =
        new(McpHealthStatus.Healthy, 0, 0, null, null, null);
}

public interface IMcpHealthTracker
{
    bool TryEnter(string key, OrgId org, string slug, out string? error);
    void RecordSuccess(string key, OrgId org, string slug);
    void RecordFailure(string key, OrgId org, string slug, string scrubbedError);
    void ReleaseProbe(string key);
    void Reset(string key);
    void ResetServer(OrgId org, string slug);
    McpServerHealth GetServerHealth(OrgId org, string slug);
}

/// <summary>
/// Per-session and per-server reconnect circuit breaker with exponential backoff preventing tight crash-restart
/// or unreachable-endpoint loops for both stdio and Streamable HTTP MCP servers.
/// </summary>
public sealed class McpHealthTracker : IMcpHealthTracker
{
    private enum State { Closed, Open, HalfOpen }

    private sealed class Entry
    {
        public readonly object Gate = new();
        public Guid OrgId;
        public string Slug = "";
        public State State = State.Closed;
        public readonly Queue<DateTimeOffset> Failures = new();
        public int ConsecutiveTrips;
        public DateTimeOffset OpenUntil;
        public string? LastError;
        public DateTimeOffset? LastSuccessAt;
        public bool HalfOpenProbeInFlight;
    }

    private readonly McpStdioOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<double>? _jitterMultiplier;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    [ActivatorUtilitiesConstructor]
    public McpHealthTracker(IOptions<McpStdioOptions> options, TimeProvider time)
        : this(options.Value, time, static () => 0.85 + Random.Shared.NextDouble() * 0.30)
    {
    }

    public McpHealthTracker(McpStdioOptions options, TimeProvider time, Func<double>? jitterMultiplier = null)
    {
        _options = options;
        _time = time;
        _jitterMultiplier = jitterMultiplier;
    }

    public bool TryEnter(string key, OrgId org, string slug, out string? error)
    {
        var entry = _entries.GetOrAdd(key, _ => new Entry { OrgId = org.Value, Slug = slug });
        var now = _time.GetUtcNow();

        lock (entry.Gate)
        {
            entry.OrgId = org.Value;
            entry.Slug = slug;

            if (entry.State == State.Closed)
            {
                error = null;
                return true;
            }

            if (entry.State == State.Open)
            {
                if (now < entry.OpenUntil)
                {
                    var remaining = Math.Max(1, (int)Math.Ceiling((entry.OpenUntil - now).TotalSeconds));
                    var suffix = string.IsNullOrWhiteSpace(entry.LastError) ? "" : $" Last error: {entry.LastError}";
                    error = $"MCP server \"{slug}\" is temporarily paused after repeated failures (retry in {remaining}s).{suffix}";
                    return false;
                }

                entry.State = State.HalfOpen;
                entry.HalfOpenProbeInFlight = true;
                error = null;
                return true;
            }

            // HalfOpen: allow only one probe at a time.
            if (entry.HalfOpenProbeInFlight)
            {
                error = $"MCP server \"{slug}\" is currently recovering from previous failures; retry shortly.";
                return false;
            }

            entry.HalfOpenProbeInFlight = true;
            error = null;
            return true;
        }
    }

    public void RecordSuccess(string key, OrgId org, string slug)
    {
        var now = _time.GetUtcNow();
        var entry = _entries.GetOrAdd(key, _ => new Entry { OrgId = org.Value, Slug = slug });

        lock (entry.Gate)
        {
            entry.OrgId = org.Value;
            entry.Slug = slug;
            entry.State = State.Closed;
            entry.Failures.Clear();
            entry.ConsecutiveTrips = 0;
            entry.OpenUntil = default;
            entry.LastError = null;
            entry.LastSuccessAt = now;
            entry.HalfOpenProbeInFlight = false;
        }
    }

    public void ReleaseProbe(string key)
    {
        if (!_entries.TryGetValue(key, out var entry))
            return;

        lock (entry.Gate)
        {
            entry.HalfOpenProbeInFlight = false;
        }
    }

    public void RecordFailure(string key, OrgId org, string slug, string scrubbedError)
    {
        var entry = _entries.GetOrAdd(key, _ => new Entry { OrgId = org.Value, Slug = slug });
        var now = _time.GetUtcNow();
        var threshold = Math.Max(1, _options.CircuitBreakerFailureThreshold);
        var window = _options.CircuitBreakerFailureWindow > TimeSpan.Zero
            ? _options.CircuitBreakerFailureWindow
            : TimeSpan.FromMinutes(2);

        lock (entry.Gate)
        {
            entry.OrgId = org.Value;
            entry.Slug = slug;
            entry.LastError = scrubbedError.Length <= 300 ? scrubbedError : scrubbedError[..300] + "…";

            if (entry.State == State.HalfOpen)
            {
                entry.State = State.Open;
                entry.ConsecutiveTrips++;
                entry.OpenUntil = now + ComputeBackoff(entry.ConsecutiveTrips);
                entry.HalfOpenProbeInFlight = false;
                return;
            }

            while (entry.Failures.Count > 0 && now - entry.Failures.Peek() > window)
                entry.Failures.Dequeue();

            entry.Failures.Enqueue(now);

            if (entry.Failures.Count >= threshold)
            {
                entry.State = State.Open;
                entry.ConsecutiveTrips = Math.Max(1, entry.ConsecutiveTrips + 1);
                entry.OpenUntil = now + ComputeBackoff(entry.ConsecutiveTrips);
                entry.Failures.Clear();
            }
        }
    }

    public void Reset(string key)
    {
        _entries.TryRemove(key, out _);
    }

    public void ResetServer(OrgId org, string slug)
    {
        foreach (var (key, entry) in _entries)
        {
            if (entry.OrgId == org.Value && string.Equals(entry.Slug, slug, StringComparison.Ordinal))
                _entries.TryRemove(key, out _);
        }
    }

    public McpServerHealth GetServerHealth(OrgId org, string slug)
    {
        var now = _time.GetUtcNow();
        var window = _options.CircuitBreakerFailureWindow > TimeSpan.Zero
            ? _options.CircuitBreakerFailureWindow
            : TimeSpan.FromMinutes(2);

        var found = false;
        var worst = McpHealthStatus.Healthy;
        var maxTrips = 0;
        var maxFailures = 0;
        DateTimeOffset? latestRetryAt = null;
        string? lastError = null;
        DateTimeOffset? lastSuccessAt = null;

        foreach (var entry in _entries.Values)
        {
            lock (entry.Gate)
            {
                if (entry.OrgId != org.Value || !string.Equals(entry.Slug, slug, StringComparison.Ordinal))
                    continue;

                found = true;
                while (entry.Failures.Count > 0 && now - entry.Failures.Peek() > window)
                    entry.Failures.Dequeue();

                var recentFailures = entry.Failures.Count;
                var status = entry.State switch
                {
                    State.Open => now >= entry.OpenUntil ? McpHealthStatus.HalfOpen : McpHealthStatus.Open,
                    State.HalfOpen => McpHealthStatus.HalfOpen,
                    _ => recentFailures > 0 ? McpHealthStatus.Degraded : McpHealthStatus.Healthy,
                };

                if (Severity(status) > Severity(worst))
                    worst = status;

                if (entry.ConsecutiveTrips > maxTrips)
                    maxTrips = entry.ConsecutiveTrips;
                if (recentFailures > maxFailures)
                    maxFailures = recentFailures;

                if (status == McpHealthStatus.Open && (latestRetryAt is null || entry.OpenUntil > latestRetryAt))
                    latestRetryAt = entry.OpenUntil;

                if (!string.IsNullOrWhiteSpace(entry.LastError))
                    lastError = entry.LastError;

                if (entry.LastSuccessAt is { } ok && (lastSuccessAt is null || ok > lastSuccessAt))
                    lastSuccessAt = ok;
            }
        }

        return found
            ? new McpServerHealth(worst, maxTrips, maxFailures, latestRetryAt, lastError, lastSuccessAt)
            : McpServerHealth.Healthy;
    }

    private TimeSpan ComputeBackoff(int consecutiveTrips)
    {
        var baseDuration = _options.CircuitBreakerOpenDuration > TimeSpan.Zero
            ? _options.CircuitBreakerOpenDuration
            : TimeSpan.FromSeconds(5);
        var maxDuration = _options.CircuitBreakerMaxOpenDuration >= baseDuration
            ? _options.CircuitBreakerMaxOpenDuration
            : TimeSpan.FromMinutes(5);

        var exponent = Math.Min(Math.Max(0, consecutiveTrips - 1), 10);
        var rawSeconds = Math.Min(maxDuration.TotalSeconds, baseDuration.TotalSeconds * Math.Pow(2, exponent));
        if (_jitterMultiplier is not null)
        {
            rawSeconds *= _jitterMultiplier();
            rawSeconds = Math.Clamp(rawSeconds, baseDuration.TotalSeconds * 0.5, maxDuration.TotalSeconds);
        }

        return TimeSpan.FromSeconds(rawSeconds);
    }

    private static int Severity(McpHealthStatus status) => status switch
    {
        McpHealthStatus.Open => 3,
        McpHealthStatus.HalfOpen => 2,
        McpHealthStatus.Degraded => 1,
        _ => 0,
    };
}
