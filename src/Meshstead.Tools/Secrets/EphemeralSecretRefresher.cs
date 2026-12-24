using System.Collections.Concurrent;

namespace Meshstead.Secrets;

/// <summary>
/// Coordinates lazy single-flight refresh for ephemeral secrets (such as OAuth access tokens).
/// Refreshes strictly on demand when <c>expiresAt - now &lt;= RefreshSkew</c> (60 seconds) with zero background polling.
/// Never logs or prints secret values.
/// </summary>
public sealed class EphemeralSecretRefresher(TimeProvider? time = null)
{
    public static readonly TimeSpan RefreshSkew = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, KeySlot> _slots = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns a fresh cached value for <paramref name="key"/> (or <paramref name="seed"/> if none is cached yet and it has more than
    /// <see cref="RefreshSkew"/> remaining), otherwise runs <paramref name="refresh"/> under a per-key single-flight lock.
    /// </summary>
    public async ValueTask<EphemeralSecretResult> GetOrRefreshAsync(
        string key,
        EphemeralSecretValue? seed,
        Func<CancellationToken, Task<EphemeralSecretResult>> refresh,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(refresh);

        var slot = _slots.GetOrAdd(key, static _ => new KeySlot());
        var now = _time.GetUtcNow();
        var cached = slot.Cached;
        if (IsFresh(cached, now))
            return EphemeralSecretResult.Ok(cached!);
        if (cached is null && IsFresh(seed, now))
        {
            slot.SetIfNewer(seed!);
            return EphemeralSecretResult.Ok(seed!);
        }

        await slot.Gate.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            cached = slot.Cached;
            if (IsFresh(cached, now))
                return EphemeralSecretResult.Ok(cached!);

            var result = await refresh(ct);
            if (result.Succeeded && result.Secret is { } refreshed)
                slot.Cached = refreshed;
            return result;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>Drops any cached value for <paramref name="key"/> (for example after disconnect or revocation).</summary>
    public void Invalidate(string key)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (_slots.TryGetValue(key, out var slot))
            slot.Cached = null;
    }

    /// <summary>True when <paramref name="value"/> is non-null and has no expiry or strictly more than <see cref="RefreshSkew"/> remaining.</summary>
    public static bool IsFresh(EphemeralSecretValue? value, DateTimeOffset now) =>
        value is not null && (value.ExpiresAt is null || value.ExpiresAt.Value - now > RefreshSkew);

    public override string ToString() => nameof(EphemeralSecretRefresher);

    private sealed class KeySlot
    {
        private readonly object _cacheLock = new();
        private EphemeralSecretValue? _cached;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public EphemeralSecretValue? Cached
        {
            get
            {
                lock (_cacheLock) return _cached;
            }
            set
            {
                lock (_cacheLock) _cached = value;
            }
        }

        public void SetIfNewer(EphemeralSecretValue value)
        {
            lock (_cacheLock)
            {
                if (_cached is null)
                    _cached = value;
            }
        }
    }
}
