namespace Meshstead.Node;

/// <summary>
/// Thread-safe in-memory lease tracker for opt-in <c>device_cua</c> desktop control under
/// <see cref="Meshstead.NodeProtocol.NodeCuaPosture.Lease"/> posture. Leases expire automatically
/// via the injected <see cref="TimeProvider"/> and are immediately revoked on cancel, disconnect,
/// or explicit <c>meshstead-node cua revoke</c> / <c>revoke_lease</c>.
/// </summary>
public sealed class NodeCuaLeaseManager(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();

    private DateTimeOffset? _expiresAt;
    private string? _agentName;
    private string? _reason;
    private string? _lastRevokeReason;

    public string? LastRevokeReason
    {
        get
        {
            lock (_lock) return _lastRevokeReason;
        }
    }

    public bool TryGetActive(out DateTimeOffset expiresAt)
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            if (_expiresAt is { } exp && exp > now)
            {
                expiresAt = exp;
                return true;
            }

            _expiresAt = null;
            _agentName = null;
            _reason = null;
            expiresAt = default;
            return false;
        }
    }

    public bool TryGetActiveDetails(out DateTimeOffset expiresAt, out string? agentName, out string? reason)
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            if (_expiresAt is { } exp && exp > now)
            {
                expiresAt = exp;
                agentName = _agentName;
                reason = _reason;
                return true;
            }

            _expiresAt = null;
            _agentName = null;
            _reason = null;
            expiresAt = default;
            agentName = null;
            reason = null;
            return false;
        }
    }

    public DateTimeOffset Grant(TimeSpan duration, string? agentName = null, string? reason = null)
    {
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration), "CUA lease duration must be positive.");

        lock (_lock)
        {
            var expiresAt = _clock.GetUtcNow() + duration;
            _expiresAt = expiresAt;
            _agentName = string.IsNullOrWhiteSpace(agentName) ? null : agentName.Trim();
            _reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            _lastRevokeReason = null;
            return expiresAt;
        }
    }

    public bool Revoke(string reason)
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            var wasActive = _expiresAt is { } exp && exp > now;
            _expiresAt = null;
            _agentName = null;
            _reason = null;
            _lastRevokeReason = string.IsNullOrWhiteSpace(reason) ? "Revoked" : reason.Trim();
            return wasActive;
        }
    }
}
