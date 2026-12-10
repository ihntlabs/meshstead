namespace Meshstead.Tools.Mcp;

/// <summary>Configuration for the persistent stdio MCP runner, idle reaper, and reconnect circuit breaker.</summary>
public sealed class McpStdioOptions
{
    public const string Section = "Meshstead:Mcp:Stdio";

    /// <summary>How long an idle stdio MCP session stays warm before being reaped and shut down.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How often the background idle reaper scans for expired stdio MCP sessions.</summary>
    public TimeSpan ReaperInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Grace period given to an MCP process group on SIGTERM before SIGKILL.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Overall timeout budget for <c>tools/list</c> discovery runs.</summary>
    public TimeSpan DiscoverTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Overall timeout budget for <c>tools/call</c> operations.</summary>
    public TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Consecutive process/startup failures within <see cref="CircuitBreakerFailureWindow"/> before opening the circuit.</summary>
    public int CircuitBreakerFailureThreshold { get; set; } = 3;

    /// <summary>Sliding window over which consecutive startup/crash failures count toward opening the circuit.</summary>
    public TimeSpan CircuitBreakerFailureWindow { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Base duration the circuit remains open before allowing a single half-open probe attempt (doubles on consecutive trips).</summary>
    public TimeSpan CircuitBreakerOpenDuration { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Maximum backoff cap when the circuit breaker trips repeatedly.</summary>
    public TimeSpan CircuitBreakerMaxOpenDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Maximum automatic retries for transient HTTP transport or 429/5xx errors on read-only/idempotent requests.</summary>
    public int HttpTransientRetries { get; set; } = 2;
}
