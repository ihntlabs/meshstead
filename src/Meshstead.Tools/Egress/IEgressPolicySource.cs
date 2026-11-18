namespace Meshstead.Tools;

/// <summary>
/// What a command's network window reads once, when it opens (<see cref="EgressWindows.OpenAsync"/>): whether workspace network is on
/// for the org. The one switch governs a private chat's commands and a shared room's alike, whatever the room's kind or its member
/// count. <see cref="Off"/> is the refusing side.
/// </summary>
public sealed record EgressPolicy(bool OrgOn)
{
    /// <summary>Off: what a missing org, or a missing or deleted room, reads as, and what a cut window becomes.</summary>
    public static EgressPolicy Off { get; } = new(false);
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
}

/// <summary>The policy source registered when the host registers none: every org and room reads as off, so no connection is allowed.</summary>
public sealed class NoEgressPolicySource : IEgressPolicySource
{
    public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) => Task.FromResult(EgressPolicy.Off);
}
