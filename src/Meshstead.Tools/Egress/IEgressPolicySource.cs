using Meshstead.Orgs;

namespace Meshstead.Tools;

/// <summary>
/// What a command's network window reads once, when it opens (<see cref="EgressWindows.OpenAsync"/>): whether workspace network is on
/// for the org, and (when <see cref="Allowlists"/> is set) the normalized host patterns allowed for that window. The one switch governs
/// a private chat's commands and a shared room's alike, whatever the room's kind or its member count. <see cref="Off"/> is the
/// refusing side.
/// </summary>
public sealed record EgressPolicy(bool OrgOn, IReadOnlyList<IReadOnlySet<string>>? Allowlists = null)
{
    /// <summary>Off: what a missing org, or a missing or deleted room, reads as, and what a cut window becomes.</summary>
    public static EgressPolicy Off { get; } = new(false);

    /// <summary>True when one or more host allow-lists restrict outbound destinations.</summary>
    public bool IsRestricted => Allowlists is { Count: > 0 };

    /// <summary>Builds a restricted allow-list policy (network is on, but limited to <paramref name="patterns"/>).</summary>
    public static EgressPolicy Restricted(IReadOnlySet<string> patterns) =>
        new(true, [patterns ?? throw new ArgumentNullException(nameof(patterns))]);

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

    /// <summary>Intersects two concurrent command windows: both must allow network and every active allow-list must match.</summary>
    public static EgressPolicy Intersect(EgressPolicy? a, EgressPolicy? b)
    {
        if (a is null) return b ?? Off;
        if (b is null) return a;
        if (!a.OrgOn || !b.OrgOn) return Off;
        if (a.Allowlists is null && b.Allowlists is null) return new EgressPolicy(true);
        var combined = new List<IReadOnlySet<string>>();
        if (a.Allowlists is not null) combined.AddRange(a.Allowlists);
        if (b.Allowlists is not null) combined.AddRange(b.Allowlists);
        return new EgressPolicy(true, combined);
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
    Task<EgressPolicy> ReadForOrgAsync(OrgId org, CancellationToken ct) => ReadAsync(org, new RoomId(Guid.Empty), ct);
}

/// <summary>The policy source registered when the host registers none: every org and room reads as off, so no connection is allowed.</summary>
public sealed class NoEgressPolicySource : IEgressPolicySource
{
    public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) => Task.FromResult(EgressPolicy.Off);
    public Task<EgressPolicy> ReadForOrgAsync(OrgId org, CancellationToken ct) => Task.FromResult(EgressPolicy.Off);
}
