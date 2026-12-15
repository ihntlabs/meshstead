namespace Meshstead.Node;

/// <summary>
/// Thread-safe per-server-slug in-memory lease tracker for local MCP servers under
/// <see cref="Meshstead.NodeProtocol.NodeLocalMcpPosture.Lease"/> posture (1–15 minutes,
/// <see cref="TimeProvider"/>-backed).
/// </summary>
public sealed class NodeMcpLeaseManager(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lastRevokeReasons = new(StringComparer.OrdinalIgnoreCase);

    public string? GetLastRevokeReason(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        lock (_lock)
            return _lastRevokeReasons.TryGetValue(slug.Trim(), out var reason) ? reason : null;
    }

    public bool TryGetActive(string slug, out DateTimeOffset expiresAt)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            expiresAt = default;
            return false;
        }

        var key = slug.Trim();
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            if (_leases.TryGetValue(key, out var exp) && exp > now)
            {
                expiresAt = exp;
                return true;
            }

            _leases.Remove(key);
            expiresAt = default;
            return false;
        }
    }

    public DateTimeOffset Grant(string slug, TimeSpan duration, string? agentName = null, string? reason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration), "MCP lease duration must be positive.");

        var min = TimeSpan.FromMinutes(Meshstead.NodeProtocol.NodeLimits.MinCuaLeaseMinutes);
        var max = TimeSpan.FromMinutes(Meshstead.NodeProtocol.NodeLimits.MaxCuaLeaseMinutes);
        var clamped = duration < min ? min : (duration > max ? max : duration);

        _ = agentName;
        _ = reason;
        var key = slug.Trim().ToLowerInvariant();
        lock (_lock)
        {
            var expiresAt = _clock.GetUtcNow() + clamped;
            _leases[key] = expiresAt;
            _lastRevokeReasons.Remove(key);
            return expiresAt;
        }
    }

    public bool Revoke(string slug, string reason)
    {
        if (string.IsNullOrWhiteSpace(slug)) return false;
        var key = slug.Trim().ToLowerInvariant();
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            var wasActive = _leases.TryGetValue(key, out var exp) && exp > now;
            _leases.Remove(key);
            _lastRevokeReasons[key] = string.IsNullOrWhiteSpace(reason) ? "Revoked" : reason.Trim();
            return wasActive;
        }
    }

    public int RevokeAll(string reason)
    {
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "Revoked" : reason.Trim();
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            var activeCount = 0;
            foreach (var (key, exp) in _leases)
            {
                if (exp > now)
                    activeCount++;
                _lastRevokeReasons[key] = normalizedReason;
            }
            _leases.Clear();
            return activeCount;
        }
    }

    public IReadOnlyDictionary<string, DateTimeOffset> GetActiveExpiries()
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            var expired = new List<string>();
            var active = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, exp) in _leases)
            {
                if (exp > now)
                    active[key] = exp;
                else
                    expired.Add(key);
            }
            foreach (var key in expired)
                _leases.Remove(key);
            return active;
        }
    }
}
