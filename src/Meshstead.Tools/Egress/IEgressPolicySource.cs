using System.Collections.Frozen;
using Meshstead.Orgs;

namespace Meshstead.Tools;

/// <summary>
/// What a command's network window reads once, when it opens (<see cref="EgressWindows.OpenAsync"/>): whether workspace network is on
/// for the org, (when <see cref="Allowlists"/> is set) the normalized host patterns allowed for that window, and (when
/// <see cref="Destinations"/> is set) admin-approved endpoints that lift the HTTPS/port-443 restriction. The one switch governs
/// a private chat's commands and a shared room's alike, whatever the room's kind or its member count. <see cref="Off"/> is the
/// refusing side.
/// </summary>
public sealed record EgressPolicy(
    bool OrgOn,
    IReadOnlyList<IReadOnlySet<string>>? Allowlists = null,
    IReadOnlyDictionary<(string Host, int Port), ApprovedDestination?>? Destinations = null)
{
    private static readonly FrozenSet<(string Host, int Port)> EmptyDestinations = FrozenSet<(string Host, int Port)>.Empty;
    private IReadOnlySet<(string Host, int Port)>? _destinationKeys;

    /// <summary>Off: what a missing org, or a missing or deleted room, reads as, and what a cut window becomes.</summary>
    public static EgressPolicy Off { get; } = new(false);

    /// <summary>True when one or more host allow-lists restrict outbound destinations.</summary>
    public bool IsRestricted => Allowlists is { Count: > 0 };

    /// <summary>Builds a restricted allow-list policy (network is on, but limited to <paramref name="patterns"/>).</summary>
    public static EgressPolicy Restricted(
        IReadOnlySet<string> patterns,
        IReadOnlyDictionary<(string Host, int Port), ApprovedDestination?>? destinations = null) =>
        new(true, [patterns ?? throw new ArgumentNullException(nameof(patterns))], destinations);

    /// <summary>The approved (host, port) endpoints for this policy (empty when none are registered).</summary>
    public IReadOnlySet<(string Host, int Port)> DestinationKeys =>
        _destinationKeys ??= Destinations is { Count: > 0 } d ? d.Keys.ToFrozenSet() : EmptyDestinations;

    /// <summary>
    /// Looks up an approved endpoint for <paramref name="host"/> and <paramref name="port"/>.
    /// Returns true when listed, setting <paramref name="pinned"/> to the pinned LAN destination or null for an unpinned public endpoint.
    /// </summary>
    public bool TryGetApprovedDestination(string host, int port, out ApprovedDestination? pinned)
    {
        if (Destinations is { Count: > 0 }
            && GuardedConnector.NormaliseHost(host) is { } normal
            && Destinations.TryGetValue((normal, port), out pinned))
            return true;
        pinned = null;
        return false;
    }

    /// <summary>Returns a copy of this policy with <paramref name="host"/>:<paramref name="port"/> removed if present.</summary>
    internal EgressPolicy WithoutDestination(string host, int port)
    {
        if (Destinations is not { Count: > 0 }) return this;
        var normal = GuardedConnector.NormaliseHost(host) ?? host;
        if (!Destinations.ContainsKey((normal, port))) return this;
        var next = new Dictionary<(string Host, int Port), ApprovedDestination?>(Destinations);
        next.Remove((normal, port));
        return this with { Destinations = next.Count > 0 ? next : null };
    }

    /// <summary>
    /// True when <paramref name="host"/> is allowed by every active allow-list in this policy (or when unrestricted).
    /// </summary>
    public bool AllowsHost(string host)
    {
        if (Allowlists is null || Allowlists.Count == 0) return true;
        foreach (var set in Allowlists)
        {
            if (!WorkspaceNetworkAllowlist.Allows(host, set)) return false;
        }
        return true;
    }

    /// <summary>Intersects two concurrent command windows: both must allow network, every active allow-list must match, and both must carry matching approved destinations.</summary>
    public static EgressPolicy Intersect(EgressPolicy? a, EgressPolicy? b)
    {
        if (a is null) return b ?? Off;
        if (b is null) return a;
        if (!a.OrgOn || !b.OrgOn) return Off;

        var combined = a.Allowlists is null && b.Allowlists is null ? null : new List<IReadOnlySet<string>>();
        if (combined is not null)
        {
            if (a.Allowlists is not null) combined.AddRange(a.Allowlists);
            if (b.Allowlists is not null) combined.AddRange(b.Allowlists);
        }

        Dictionary<(string Host, int Port), ApprovedDestination?>? destinations = null;
        if (a.Destinations is { Count: > 0 } ad && b.Destinations is { Count: > 0 } bd)
        {
            foreach (var (key, valA) in ad)
            {
                if (!bd.TryGetValue(key, out var valB)) continue;
                if (SamePin(valA, valB))
                    (destinations ??= [])[key] = valA;
            }
        }

        return new EgressPolicy(true, combined, destinations is { Count: > 0 } ? destinations : null);
    }

    private static bool SamePin(ApprovedDestination? a, ApprovedDestination? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return a.Host == b.Host && a.Port == b.Port && a.AllowSelfHost == b.AllowSelfHost && a.Addresses.SequenceEqual(b.Addresses);
    }
}

/// <summary>
/// Reads an org's and a room's settings for the egress gate. Registered as a singleton, because the singleton
/// <see cref="EgressWindows"/> reads it; an implementation over Marten opens its own query session for each read. A missing org or room
/// reads as <see cref="EgressPolicy.Off"/>. The host registers its own; until it does, <see cref="NoEgressPolicySource"/> answers
/// <see cref="EgressPolicy.Off"/> for everything.
/// </summary>
public interface IEgressPolicySource
{
    Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct);
    Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, string? workspaceKey, CancellationToken ct) => ReadAsync(org, room, ct);
    Task<EgressPolicy> ReadForOrgAsync(OrgId org, CancellationToken ct) => ReadAsync(org, new RoomId(Guid.Empty), ct);
}

/// <summary>The policy source registered when the host registers none: every org and room reads as off, so no connection is allowed.</summary>
public sealed class NoEgressPolicySource : IEgressPolicySource
{
    public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) => Task.FromResult(EgressPolicy.Off);
    public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, string? workspaceKey, CancellationToken ct) => Task.FromResult(EgressPolicy.Off);
    public Task<EgressPolicy> ReadForOrgAsync(OrgId org, CancellationToken ct) => Task.FromResult(EgressPolicy.Off);
}
