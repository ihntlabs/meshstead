using System.Collections.Concurrent;

namespace Meshstead.Agents;

/// <summary>Supported authentication schemes for HTTP A2A v1.0 peer agents.</summary>
public static class A2aAuthSchemes
{
    public const string None = "None";
    public const string Bearer = "Bearer";
    public const string ApiKey = "ApiKey";
    public const string DefaultApiKeyHeader = "X-API-Key";

    public static string Normalize(string? scheme) =>
        scheme?.Trim() switch
        {
            null or "" => None,
            var s when string.Equals(s, None, StringComparison.OrdinalIgnoreCase) => None,
            var s when string.Equals(s, Bearer, StringComparison.OrdinalIgnoreCase) => Bearer,
            var s when string.Equals(s, ApiKey, StringComparison.OrdinalIgnoreCase) => ApiKey,
            var other => throw new ArgumentException($"Unsupported A2A auth scheme '{other}'. Expected None, Bearer, or ApiKey."),
        };
}

/// <summary>Runtime-only credentials passed to <see cref="IA2aAgentClient"/>. Never persisted or logged.</summary>
public sealed record A2aAuthCredentials(string Scheme, string? HeaderName, string? Token);

/// <summary>Request to discover and validate an external HTTP A2A peer's Agent Card.</summary>
public sealed record A2aDiscoveryRequest(
    string Url,
    bool AllowInternalNetwork = false,
    bool AllowSelfHost = false,
    A2aAuthCredentials? Auth = null);

/// <summary>Validated Agent Card metadata and pinned resolved addresses captured at discovery time.</summary>
public sealed record A2aDiscoveredCard(
    string BaseUrl,
    string RpcEndpointUrl,
    string AgentCardUrl,
    string Name,
    string? Description,
    string? ProtocolVersion,
    bool StreamingSupported,
    bool IsInternalHost,
    IReadOnlyList<string> ResolvedAddresses,
    IReadOnlyList<A2aSkillSummary> Skills);

/// <summary>Thrown when Agent Card discovery or SSRF/origin validation fails.</summary>
public sealed class A2aDiscoveryException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Kind of streaming update emitted during an HTTP A2A v1.0 turn.</summary>
public enum A2aTurnUpdateKind
{
    TextDelta = 0,
    StatusUpdate = 1,
    ArtifactUpdate = 2,
    ContextUpdated = 3,
}

/// <summary>A single streaming update parsed from an A2A <c>message/stream</c> SSE response.</summary>
public sealed record A2aTurnUpdate(
    A2aTurnUpdateKind Kind,
    string? Text = null,
    string? ContextId = null,
    string? TaskId = null,
    string? TaskState = null,
    bool IsFinal = false);

/// <summary>Outbound turn payload sent to an external HTTP A2A v1.0 peer.</summary>
public sealed record A2aTurnRequest(
    Guid OrgId,
    Guid ThreadId,
    Guid TurnId,
    string AgentId,
    A2aAgentConfig Config,
    string? ExistingContextId,
    string PromptText,
    string? FallbackHistorySummary,
    A2aAuthCredentials? Auth = null);

/// <summary>Outcome of an HTTP A2A v1.0 turn.</summary>
public sealed record A2aTurnResult(
    bool Ok,
    string FinalText,
    string? ContextId,
    string? TaskId,
    string? TaskState,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool UsedFallbackSend = false);

/// <summary>SSRF-hardened HTTP client contract for A2A v1.0 peer agents.</summary>
public interface IA2aAgentClient
{
    Task<A2aDiscoveredCard> DiscoverAsync(A2aDiscoveryRequest request, CancellationToken ct);

    Task<A2aTurnResult> SendTurnAsync(
        A2aTurnRequest request,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct);

    Task CancelTaskAsync(A2aAgentConfig config, string taskId, A2aAuthCredentials? auth, CancellationToken ct);
}

/// <summary>
/// Seam allowing <c>Meshstead.Agent</c>'s <c>RunA2aAgentTurnHandler</c> to unseal A2A auth tokens
/// without referencing <c>Meshstead.Tools</c> or bypassing <c>A2aAgentSecretStore</c>.
/// </summary>
public interface IA2aAgentSecretReader
{
    Task<string?> OpenAuthTokenAsync(AgentDefinition agent, CancellationToken ct);
}

public sealed class NoA2aAgentSecretReader : IA2aAgentSecretReader
{
    public static readonly NoA2aAgentSecretReader Instance = new();

    public Task<string?> OpenAuthTokenAsync(AgentDefinition agent, CancellationToken ct) =>
        Task.FromResult<string?>(null);
}

/// <summary>
/// Tracks in-flight A2A turns so <c>StopTurn</c> can immediately cancel the local HTTP/SSE stream
/// and dispatch a best-effort JSON-RPC <c>tasks/cancel</c> call to the remote A2A peer.
/// </summary>
public sealed class A2aTurnCancellationRegistry
{
    private sealed class Entry(
        CancellationTokenSource cts,
        Func<string, CancellationToken, Task>? cancelRemoteAsync)
    {
        private readonly object _gate = new();
        private string? _taskId;

        public CancellationTokenSource Cts { get; } = cts;
        public Func<string, CancellationToken, Task>? CancelRemoteAsync { get; } = cancelRemoteAsync;

        public string? TaskId
        {
            get { lock (_gate) return _taskId; }
            set { lock (_gate) _taskId = value; }
        }
    }

    private sealed class Registration(A2aTurnCancellationRegistry registry, Guid turnId, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            registry._entries.TryRemove(new KeyValuePair<Guid, Entry>(turnId, entry));
        }
    }

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    /// <summary>Number of currently tracked active A2A turns.</summary>
    public int ActiveCount => _entries.Count;

    /// <summary>Registers an active A2A turn until the returned handle is disposed.</summary>
    public IDisposable Register(
        Guid turnId,
        CancellationTokenSource cts,
        Func<string, CancellationToken, Task>? cancelRemoteAsync = null)
    {
        ArgumentNullException.ThrowIfNull(cts);
        var entry = new Entry(cts, cancelRemoteAsync);
        _entries[turnId] = entry;
        return new Registration(this, turnId, entry);
    }

    /// <summary>Records the remote A2A task id as soon as it appears on the stream so cancellation can target it.</summary>
    public void SetTaskId(Guid turnId, string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        if (_entries.TryGetValue(turnId, out var entry))
            entry.TaskId = taskId;
    }

    /// <summary>Reads the remote A2A task id for an active turn, if captured.</summary>
    public bool TryGetTaskId(Guid turnId, out string? taskId)
    {
        if (_entries.TryGetValue(turnId, out var entry))
        {
            taskId = entry.TaskId;
            return !string.IsNullOrWhiteSpace(taskId);
        }
        taskId = null;
        return false;
    }

    /// <summary>
    /// Cancels the local token source for <paramref name="turnId"/> and, if a remote task id was captured,
    /// invokes the registered best-effort <c>tasks/cancel</c> callback.
    /// </summary>
    public async Task<bool> CancelAsync(Guid turnId, CancellationToken ct = default)
    {
        if (!_entries.TryGetValue(turnId, out var entry))
            return false;

        try
        {
            await entry.Cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Turn finished concurrently while cancelling.
        }

        var taskId = entry.TaskId;
        var remote = entry.CancelRemoteAsync;
        if (!string.IsNullOrWhiteSpace(taskId) && remote is not null)
        {
            try
            {
                await remote(taskId, ct);
            }
            catch
            {
                // Best-effort remote cancellation never breaks local stop.
            }
        }

        return true;
    }
}
