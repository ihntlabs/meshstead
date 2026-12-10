using System.Collections.Concurrent;
using Marten;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Mcp;

public interface IMcpElicitationHandler
{
    Task<McpElicitationResolution> RequestAsync(string message, McpElicitationSchema schema, CancellationToken ct);
}

public interface IMcpElicitationNotifier
{
    Task NotifyRequestedAsync(McpElicitationRequestInfo request, CancellationToken ct);
    Task NotifyUpdatedAsync(McpElicitationRequestInfo request, CancellationToken ct);
}

public sealed class NullMcpElicitationNotifier : IMcpElicitationNotifier
{
    public Task NotifyRequestedAsync(McpElicitationRequestInfo request, CancellationToken ct) => Task.CompletedTask;
    public Task NotifyUpdatedAsync(McpElicitationRequestInfo request, CancellationToken ct) => Task.CompletedTask;
}

public interface ITurnLeaseExtender
{
    Task ExtendAsync(Guid threadId, Guid turnId, string callId, DateTimeOffset callsEndBy, CancellationToken ct);
}

public sealed class McpTurnLeaseExtender(IDocumentStore store, TimeProvider clock, ILogger<McpTurnLeaseExtender> logger) : ITurnLeaseExtender
{
    public async Task ExtendAsync(Guid threadId, Guid turnId, string callId, DateTimeOffset callsEndBy, CancellationToken ct)
    {
        try
        {
            await using var session = store.LightweightSession();
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
            if (stream.Aggregate is not { Closed: false }) return;
            stream.AppendOne(new ToolCallLeaseExtended(turnId, callId, callsEndBy, clock.GetUtcNow()));
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not extend turn lease for thread {ThreadId} turn {TurnId} call {CallId}.", threadId, turnId, callId);
        }
    }
}

public interface IMcpElicitationCoordinator
{
    Task<McpElicitationResolution> RequestAsync(
        McpServer server,
        McpToolSpec spec,
        TurnContext ctx,
        ToolCallScope? scope,
        string message,
        McpElicitationSchema schema,
        CancellationToken ct);

    IReadOnlyList<McpElicitationRequestInfo> ListForThread(Guid threadId);
    McpElicitationRequestInfo? Find(Guid id);
    bool TryComplete(Guid id, McpElicitationResolution resolution, out McpElicitationRequestInfo? updated);
    void CancelForTurn(Guid turnId);
    void CancelForThread(Guid threadId);
}

/// <summary>
/// In-memory authoritative coordinator for interactive MCP elicitations.
/// Enforces global and per-call concurrency caps, suspends the tool call's budget, extends the turn lease,
/// and notifies connected thread viewers directly without persisting sensitive user responses or deadlocking on Wolverine's outbox.
/// </summary>
public sealed class McpElicitationCoordinator(
    IMcpElicitationNotifier notifier,
    ITurnLeaseExtender leaseExtender,
    TimeProvider clock,
    ILogger<McpElicitationCoordinator> logger) : IMcpElicitationCoordinator
{
    public const int MaxGlobalPending = 3;
    public const int MaxPerCall = 3;
    public static readonly TimeSpan ElicitationTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxTotalExecution = TimeSpan.FromSeconds(630);

    private sealed class PendingEntry
    {
        public required McpElicitationRequestInfo Info { get; set; }
        public required TaskCompletionSource<McpElicitationResolution> Tcs { get; init; }
        public int Resolved;
    }

    private readonly ConcurrentDictionary<Guid, PendingEntry> _entries = new();
    private readonly Dictionary<(Guid TurnId, string CallId), int> _callCounts = new();
    private readonly object _capGate = new();

    public async Task<McpElicitationResolution> RequestAsync(
        McpServer server,
        McpToolSpec spec,
        TurnContext ctx,
        ToolCallScope? scope,
        string message,
        McpElicitationSchema schema,
        CancellationToken ct)
    {
        var turnId = scope?.TurnId ?? ctx.Turn.Value;
        var callId = scope?.CallId ?? "";
        var callKey = (turnId, callId);
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var expiresAt = now + ElicitationTimeout;

        var budget = scope?.Budget ?? TimeSpan.FromSeconds(60);
        var suspendedSoFar = scope?.TotalSuspended ?? TimeSpan.Zero;
        if (budget + suspendedSoFar + ElicitationTimeout + LeaseMargin >= MaxTotalExecution)
        {
            logger.LogInformation("Declining MCP elicitation for {Server}/{Tool}: time budget invariant exceeded.", server.Slug, spec.RemoteName);
            return new McpElicitationResolution(McpElicitationAction.Decline);
        }

        var tcs = new TaskCompletionSource<McpElicitationResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        var info = new McpElicitationRequestInfo(
            id,
            ctx.Org.Value,
            ctx.Room.Value,
            ctx.Thread.Value,
            turnId,
            callId,
            ctx.Speaker.Value,
            [.. ctx.Audience.Select(a => a.Value)],
            ctx.Agent.Value,
            server.Slug,
            server.Name,
            spec.RemoteName,
            message,
            schema,
            McpElicitationStatus.Pending,
            now,
            expiresAt);

        var entry = new PendingEntry { Info = info, Tcs = tcs };

        lock (_capGate)
        {
            PruneResolvedEntriesLocked(now);
            var activeCount = _entries.Values.Count(e => Volatile.Read(ref e.Resolved) == 0);
            if (activeCount >= MaxGlobalPending)
            {
                logger.LogInformation("Declining MCP elicitation for {Server}/{Tool}: global pending cap ({Cap}) reached.", server.Slug, spec.RemoteName, MaxGlobalPending);
                return new McpElicitationResolution(McpElicitationAction.Decline);
            }

            if (_entries.Values.Any(e => Volatile.Read(ref e.Resolved) == 0 && e.Info.TurnId == turnId && e.Info.CallId == callId))
            {
                logger.LogInformation("Declining MCP elicitation for {Server}/{Tool}: call {CallId} already has an active elicitation.", server.Slug, spec.RemoteName, callId);
                return new McpElicitationResolution(McpElicitationAction.Decline);
            }

            _callCounts.TryGetValue(callKey, out var priorCount);
            if (priorCount >= MaxPerCall)
            {
                logger.LogInformation("Declining MCP elicitation for {Server}/{Tool}: per-call cap ({Cap}) reached.", server.Slug, spec.RemoteName, MaxPerCall);
                return new McpElicitationResolution(McpElicitationAction.Decline);
            }

            _callCounts[callKey] = priorCount + 1;
            _entries[id] = entry;
        }

        IDisposable? resumeBudget = null;
        if (scope is not null && !scope.TrySuspendBudget(out resumeBudget))
        {
            ResolveInternal(entry, McpElicitationStatus.Cancelled, new McpElicitationResolution(McpElicitationAction.Cancel));
            throw new OperationCanceledException("Tool execution budget already expired.");
        }

        try
        {
            var remainingBudget = scope?.RemainingBudget ?? budget;
            var newCallsEndBy = now + ElicitationTimeout + remainingBudget + LeaseMargin;
            await leaseExtender.ExtendAsync(ctx.Thread.Value, turnId, callId, newCallsEndBy, ct);

            await SafeNotifyAsync(() => notifier.NotifyRequestedAsync(entry.Info, CancellationToken.None));

            using var timeoutCts = new CancellationTokenSource(ElicitationTimeout, clock);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            using var reg = linkedCts.Token.Register(() =>
            {
                var timedOut = timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested;
                var status = timedOut ? McpElicitationStatus.TimedOut : McpElicitationStatus.Cancelled;
                var action = timedOut ? McpElicitationAction.Decline : McpElicitationAction.Cancel;
                if (ResolveInternal(entry, status, new McpElicitationResolution(action)))
                {
                    _ = SafeNotifyAsync(() => notifier.NotifyUpdatedAsync(entry.Info, CancellationToken.None));
                }
            });

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            resumeBudget?.Dispose();
        }
    }

    public IReadOnlyList<McpElicitationRequestInfo> ListForThread(Guid threadId) =>
        _entries.Values
            .Where(e => e.Info.ThreadId == threadId && Volatile.Read(ref e.Resolved) == 0)
            .Select(e => e.Info)
            .OrderBy(e => e.CreatedAt)
            .ToList();

    public McpElicitationRequestInfo? Find(Guid id) =>
        _entries.TryGetValue(id, out var entry) ? entry.Info : null;

    public bool TryComplete(Guid id, McpElicitationResolution resolution, out McpElicitationRequestInfo? updated)
    {
        updated = null;
        if (!_entries.TryGetValue(id, out var entry))
            return false;

        var status = resolution.Action switch
        {
            McpElicitationAction.Accept => McpElicitationStatus.Accepted,
            McpElicitationAction.Decline => McpElicitationStatus.Declined,
            _ => McpElicitationStatus.Cancelled,
        };

        if (!ResolveInternal(entry, status, resolution))
            return false;

        updated = entry.Info;
        _ = SafeNotifyAsync(() => notifier.NotifyUpdatedAsync(entry.Info, CancellationToken.None));
        return true;
    }

    public void CancelForTurn(Guid turnId) => CancelMatching(e => e.Info.TurnId == turnId);

    public void CancelForThread(Guid threadId) => CancelMatching(e => e.Info.ThreadId == threadId);

    private void CancelMatching(Func<PendingEntry, bool> predicate)
    {
        foreach (var entry in _entries.Values)
        {
            if (Volatile.Read(ref entry.Resolved) != 0 || !predicate(entry)) continue;
            if (ResolveInternal(entry, McpElicitationStatus.Cancelled, new McpElicitationResolution(McpElicitationAction.Cancel)))
                _ = SafeNotifyAsync(() => notifier.NotifyUpdatedAsync(entry.Info, CancellationToken.None));
        }
    }

    private bool ResolveInternal(PendingEntry entry, McpElicitationStatus status, McpElicitationResolution resolution)
    {
        if (Interlocked.Exchange(ref entry.Resolved, 1) != 0)
            return false;

        entry.Info = entry.Info with
        {
            Status = status,
            ResolvedAt = clock.GetUtcNow(),
        };
        entry.Tcs.TrySetResult(resolution);
        return true;
    }

    private void PruneResolvedEntriesLocked(DateTimeOffset now)
    {
        var cutoff = now - TimeSpan.FromMinutes(5);
        foreach (var (entryId, entry) in _entries)
        {
            if (Volatile.Read(ref entry.Resolved) != 0 && entry.Info.ResolvedAt is { } resolvedAt && resolvedAt < cutoff)
                _entries.TryRemove(entryId, out _);
        }

        if (_callCounts.Count > 500)
        {
            var activeCallKeys = _entries.Values
                .Where(e => Volatile.Read(ref e.Resolved) == 0)
                .Select(e => (e.Info.TurnId, e.Info.CallId))
                .ToHashSet();
            foreach (var key in _callCounts.Keys.Where(k => !activeCallKeys.Contains(k)).ToList())
                _callCounts.Remove(key);
        }
    }

    private async Task SafeNotifyAsync(Func<Task> notify)
    {
        try
        {
            await notify().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to broadcast MCP elicitation notification.");
        }
    }
}
