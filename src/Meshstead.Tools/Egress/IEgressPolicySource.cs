namespace Meshstead.Tools;

/// <summary>
/// What a command's network window reads once, when it opens (<see cref="EgressWindows.OpenAsync"/>): whether workspace network is on
/// for the org, whether the room is a private chat, and whether the room's own switch is on (false until rooms have one). All false is
/// <see cref="Off"/>, and every field defaults to the refusing side: a connection is allowed only when the gate finds each one true that
/// it needs.
/// </summary>
public sealed record EgressPolicy(bool OrgOn, bool PrivateRoom, bool RoomOn)
{
    /// <summary>Nothing on: what a missing org or room reads as, and what a cut window becomes.</summary>
    public static EgressPolicy Off { get; } = new(false, false, false);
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
