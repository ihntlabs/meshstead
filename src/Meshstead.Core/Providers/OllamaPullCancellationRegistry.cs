using System.Collections.Concurrent;

namespace Meshstead.Providers;

/// <summary>
/// Thread-safe registry tracking active Ollama pull <see cref="CancellationTokenSource"/> instances and a
/// bounded TTL map of recent cancellation intents so cancelling a queued pull before execution starts is never missed.
/// </summary>
public sealed class OllamaPullCancellationRegistry(TimeProvider? clock = null)
{
    public static readonly TimeSpan IntentTtl = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _intents = new();

    public IDisposable Register(Guid pullId, Guid orgId, string providerName, CancellationTokenSource cts)
    {
        ArgumentNullException.ThrowIfNull(cts);

        var entry = new Entry(pullId, orgId, providerName, cts);
        _entries[pullId] = entry;

        if (IsCancelRequested(pullId))
            TryCancel(entry);

        return new Registration(this, entry);
    }

    public bool IsCancelRequested(Guid pullId)
    {
        if (!_intents.TryGetValue(pullId, out var requestedAt))
            return false;

        if (_clock.GetUtcNow() - requestedAt <= IntentTtl)
            return true;

        _intents.TryRemove(new KeyValuePair<Guid, DateTimeOffset>(pullId, requestedAt));
        return false;
    }

    public bool RequestCancel(Guid pullId)
    {
        var now = _clock.GetUtcNow();
        _intents[pullId] = now;
        PruneExpiredIntents(now);

        return _entries.TryGetValue(pullId, out var entry) && TryCancel(entry);
    }

    public int CancelForProvider(Guid orgId, string providerName)
    {
        var now = _clock.GetUtcNow();
        var signalled = 0;

        foreach (var entry in _entries.Values)
        {
            if (entry.OrgId != orgId || !string.Equals(entry.ProviderName, providerName, StringComparison.OrdinalIgnoreCase))
                continue;

            _intents[entry.PullId] = now;
            if (TryCancel(entry))
                signalled++;
        }

        PruneExpiredIntents(now);
        return signalled;
    }

    private void Unregister(Entry entry)
    {
        _entries.TryRemove(new KeyValuePair<Guid, Entry>(entry.PullId, entry));
        lock (entry.Gate)
        {
            entry.Disposed = true;
        }
    }

    private void PruneExpiredIntents(DateTimeOffset now)
    {
        foreach (var (id, requestedAt) in _intents)
        {
            if (now - requestedAt > IntentTtl)
                _intents.TryRemove(new KeyValuePair<Guid, DateTimeOffset>(id, requestedAt));
        }
    }

    private static bool TryCancel(Entry entry)
    {
        lock (entry.Gate)
        {
            if (entry.Disposed)
                return false;

            try
            {
                entry.Cts.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    private sealed class Entry(Guid pullId, Guid orgId, string providerName, CancellationTokenSource cts)
    {
        public Guid PullId { get; } = pullId;
        public Guid OrgId { get; } = orgId;
        public string ProviderName { get; } = providerName;
        public CancellationTokenSource Cts { get; } = cts;
        public object Gate { get; } = new();
        public bool Disposed { get; set; }
    }

    private sealed class Registration(OllamaPullCancellationRegistry owner, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Unregister(entry);
        }
    }
}
