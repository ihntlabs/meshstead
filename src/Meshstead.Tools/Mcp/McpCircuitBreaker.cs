using System.Collections.Concurrent;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// Per-session reconnect circuit breaker preventing tight crash-restart loops for failing stdio MCP servers.
/// Closed -> Open after <see cref="McpStdioOptions.CircuitBreakerFailureThreshold"/> failures within
/// <see cref="McpStdioOptions.CircuitBreakerFailureWindow"/>; Open -> HalfOpen after
/// <see cref="McpStdioOptions.CircuitBreakerOpenDuration"/>; HalfOpen -> Closed on success or Open on failure.
/// </summary>
internal sealed class McpCircuitBreaker(McpStdioOptions options, TimeProvider time)
{
    private enum State { Closed, Open, HalfOpen }

    private sealed class Entry
    {
        public readonly object Gate = new();
        public State State = State.Closed;
        public readonly Queue<DateTimeOffset> Failures = new();
        public DateTimeOffset OpenUntil;
        public string? LastError;
        public bool HalfOpenProbeInFlight;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public bool TryEnter(string key, string slug, out string? error)
    {
        var entry = _entries.GetOrAdd(key, static _ => new Entry());
        var now = time.GetUtcNow();

        lock (entry.Gate)
        {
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
                    error = $"MCP server \"{slug}\" is temporarily paused after repeated crashes (retry in {remaining}s).{suffix}";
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
                error = $"MCP server \"{slug}\" is currently recovering from previous crashes; retry shortly.";
                return false;
            }

            entry.HalfOpenProbeInFlight = true;
            error = null;
            return true;
        }
    }

    public void RecordSuccess(string key)
    {
        if (!_entries.TryGetValue(key, out var entry))
            return;

        lock (entry.Gate)
        {
            entry.State = State.Closed;
            entry.Failures.Clear();
            entry.OpenUntil = default;
            entry.LastError = null;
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

    public void RecordFailure(string key, string scrubbedError)
    {
        var entry = _entries.GetOrAdd(key, static _ => new Entry());
        var now = time.GetUtcNow();
        var threshold = Math.Max(1, options.CircuitBreakerFailureThreshold);
        var window = options.CircuitBreakerFailureWindow > TimeSpan.Zero
            ? options.CircuitBreakerFailureWindow
            : TimeSpan.FromMinutes(2);
        var openDuration = options.CircuitBreakerOpenDuration > TimeSpan.Zero
            ? options.CircuitBreakerOpenDuration
            : TimeSpan.FromSeconds(30);

        lock (entry.Gate)
        {
            entry.LastError = scrubbedError.Length <= 300 ? scrubbedError : scrubbedError[..300] + "…";

            if (entry.State == State.HalfOpen)
            {
                entry.State = State.Open;
                entry.OpenUntil = now + openDuration;
                entry.HalfOpenProbeInFlight = false;
                return;
            }

            while (entry.Failures.Count > 0 && now - entry.Failures.Peek() > window)
                entry.Failures.Dequeue();

            entry.Failures.Enqueue(now);

            if (entry.Failures.Count >= threshold)
            {
                entry.State = State.Open;
                entry.OpenUntil = now + openDuration;
                entry.Failures.Clear();
            }
        }
    }

    public void Reset(string key)
    {
        _entries.TryRemove(key, out _);
    }

    public void ResetMatching(Func<string, bool> predicate)
    {
        foreach (var key in _entries.Keys)
        {
            if (predicate(key))
                _entries.TryRemove(key, out _);
        }
    }
}
