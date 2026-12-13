using Meshstead.NodeProtocol;

namespace Meshstead.Node;

public enum CallLedgerAction
{
    StartNew = 0,
    AlreadyInFlight = 1,
    ReplayCompleted = 2,
}

/// <summary>
/// Bounded 15-minute LRU ledger of in-flight and completed <c>CallKey</c>s (<c>"{turnId:N}:{callId}"</c>)
/// on <c>meshstead-node</c>. Guarantees at-most-once execution across brief WebSocket drops and buffers
/// completed results for immediate delivery on reconnect within the 15-second grace window.
/// </summary>
public sealed class NodeCallLedger(
    int maxEntries = NodeLimits.CallLedgerMaxEntries,
    TimeSpan? ttl = null,
    TimeProvider? clock = null)
{
    private readonly int _maxEntries = Math.Max(1, maxEntries);
    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromMinutes(NodeLimits.CallLedgerTtlMinutes);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private sealed class Entry
    {
        public required string CallKey { get; init; }
        public CancellationTokenSource? Cts { get; set; }
        public NodeToolResponse? CompletedResponse { get; set; }
        public NodeToolStatusUpdate? LastStatus { get; set; }
        public bool Delivered { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public required LinkedListNode<string> LruNode { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lru = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                PruneExpiredLocked(_clock.GetUtcNow());
                return _entries.Count;
            }
        }
    }

    public int InFlightCount
    {
        get
        {
            lock (_lock)
            {
                var count = 0;
                foreach (var entry in _entries.Values)
                    if (entry.CompletedResponse is null) count++;
                return count;
            }
        }
    }

    /// <summary>
    /// Attempts to begin tracking <paramref name="callKey"/>.
    /// Returns <see cref="CallLedgerAction.StartNew"/> with a fresh <paramref name="callCts"/> for new calls,
    /// <see cref="CallLedgerAction.AlreadyInFlight"/> when currently running (never re-executes), or
    /// <see cref="CallLedgerAction.ReplayCompleted"/> with the cached <paramref name="cachedResponse"/>.
    /// </summary>
    public CallLedgerAction TryBegin(
        string callKey,
        out CancellationTokenSource? callCts,
        out NodeToolResponse? cachedResponse,
        out NodeToolStatusUpdate? lastStatus)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            PruneExpiredLocked(now);

            if (_entries.TryGetValue(callKey, out var existing))
            {
                TouchLocked(existing);
                if (existing.CompletedResponse is not null)
                {
                    callCts = null;
                    cachedResponse = existing.CompletedResponse;
                    lastStatus = null;
                    return CallLedgerAction.ReplayCompleted;
                }

                callCts = null;
                cachedResponse = null;
                lastStatus = existing.LastStatus;
                return CallLedgerAction.AlreadyInFlight;
            }

            EvictIfNeededLocked();

            var cts = new CancellationTokenSource();
            var node = _lru.AddLast(callKey);
            _entries[callKey] = new Entry
            {
                CallKey = callKey,
                Cts = cts,
                LruNode = node,
            };

            callCts = cts;
            cachedResponse = null;
            lastStatus = null;
            return CallLedgerAction.StartNew;
        }
    }

    public void RecordStatus(string callKey, NodeToolStatusUpdate status)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(callKey, out var entry) && entry.CompletedResponse is null)
            {
                entry.LastStatus = status;
                TouchLocked(entry);
            }
        }
    }

    public void Complete(string callKey, NodeToolResponse response, bool delivered)
    {
        CancellationTokenSource? ctsToDispose = null;
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            if (_entries.TryGetValue(callKey, out var entry))
            {
                ctsToDispose = entry.Cts;
                entry.Cts = null;
                entry.LastStatus = null;
                entry.CompletedResponse = response;
                entry.Delivered = delivered;
                entry.CompletedAt = now;
                TouchLocked(entry);
            }
            PruneExpiredLocked(now);
        }
        ctsToDispose?.Dispose();
    }

    public void MarkDelivered(string callKey)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(callKey, out var entry))
            {
                entry.Delivered = true;
                // Release large in-memory binary payloads (e.g. PNG screenshots) once successfully delivered.
                if (entry.CompletedResponse is { BinaryData: not null } resp)
                    entry.CompletedResponse = resp with { BinaryData = null };
            }
        }
    }

    /// <summary>Returns completed responses that were buffered while disconnected and not yet delivered.</summary>
    public IReadOnlyList<NodeToolResponse> GetUndeliveredCompleted()
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            PruneExpiredLocked(now);
            var list = new List<NodeToolResponse>();
            foreach (var entry in _entries.Values)
            {
                if (entry.CompletedResponse is { } resp && !entry.Delivered)
                    list.Add(resp);
            }
            return list;
        }
    }

    /// <summary>Returns interim status updates for in-flight calls (e.g. awaiting_approval) to re-sync after reconnect.</summary>
    public IReadOnlyList<NodeToolStatusUpdate> GetInFlightStatuses()
    {
        lock (_lock)
        {
            var list = new List<NodeToolStatusUpdate>();
            foreach (var entry in _entries.Values)
            {
                if (entry.CompletedResponse is null && entry.LastStatus is { } status)
                    list.Add(status);
            }
            return list;
        }
    }

    /// <summary>Cancels one in-flight call by key (triggers process-group kill via its CTS).</summary>
    public bool CancelCall(string callKey)
    {
        CancellationTokenSource? cts = null;
        lock (_lock)
        {
            if (_entries.TryGetValue(callKey, out var entry) && entry.CompletedResponse is null)
                cts = entry.Cts;
        }

        if (cts is null) return false;
        try { cts.Cancel(); } catch { }
        return true;
    }

    /// <summary>Cancels all in-flight calls (called when the 15s reconnect grace expires or daemon shuts down).</summary>
    public int CancelAllInFlight()
    {
        List<CancellationTokenSource> toCancel = [];
        lock (_lock)
        {
            foreach (var entry in _entries.Values)
            {
                if (entry.CompletedResponse is null && entry.Cts is { } cts)
                    toCancel.Add(cts);
            }
        }

        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); } catch { }
        }
        return toCancel.Count;
    }

    private void TouchLocked(Entry entry)
    {
        _lru.Remove(entry.LruNode);
        entry.LruNode = _lru.AddLast(entry.CallKey);
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        var node = _lru.First;
        while (node is not null)
        {
            var next = node.Next;
            if (_entries.TryGetValue(node.Value, out var entry)
                && entry.CompletedAt is { } doneAt
                && now - doneAt >= _ttl)
            {
                _entries.Remove(node.Value);
                _lru.Remove(node);
            }
            node = next;
        }
    }

    private void EvictIfNeededLocked()
    {
        // Only evict completed entries first so active in-flight calls are never orphaned.
        var node = _lru.First;
        while (_entries.Count >= _maxEntries && node is not null)
        {
            var next = node.Next;
            if (_entries.TryGetValue(node.Value, out var entry) && entry.CompletedResponse is not null)
            {
                _entries.Remove(node.Value);
                _lru.Remove(node);
            }
            node = next;
        }
    }
}
