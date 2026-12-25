using Marten.Schema;

namespace Meshstead.Devices;

/// <summary>
/// Room visibility mode for an organization-scoped <see cref="NodeDeviceKind.LanBridge"/> device.
/// </summary>
public enum LanBridgeRoomScopeMode
{
    AllOrgRooms = 0,
    SelectedRooms = 1,
}

/// <summary>
/// Server-enforced Wall-1 scope policy for a <see cref="NodeDeviceKind.LanBridge"/> device.
/// </summary>
public sealed class LanBridgeScope
{
    public LanBridgeRoomScopeMode RoomScope { get; set; } = LanBridgeRoomScopeMode.AllOrgRooms;
    public List<Guid> AllowedRoomIds { get; set; } = [];
    public bool AllowScheduledJobs { get; set; } = true;
    public bool AllowExternalChannels { get; set; } = true;
    public bool AllowSubagents { get; set; } = false;
}

/// <summary>
/// Server-enforced Wall-1 scope policy for a headless <see cref="NodeDeviceKind.WorkspaceHost"/> device.
/// Defaults to <see cref="LanBridgeRoomScopeMode.SelectedRooms"/> with an empty allowlist (fail-closed)
/// and scheduled jobs disabled.
/// </summary>
public sealed class WorkspaceHostScope
{
    public LanBridgeRoomScopeMode RoomScope { get; set; } = LanBridgeRoomScopeMode.SelectedRooms;
    public List<Guid> AllowedRoomIds { get; set; } = [];
    public List<Guid> AllowedBoardIds { get; set; } = [];
    public bool AllowScheduledJobs { get; set; } = false;
    public bool AllowSubagents { get; set; } = true;
}

/// <summary>
/// A paired <c>meshstead-node</c> device: a personal companion belonging to a single <see cref="Orgs.Person"/>,
/// an organization-scoped <see cref="NodeDeviceKind.LanBridge"/>, or a headless <see cref="NodeDeviceKind.WorkspaceHost"/>.
/// Read only through <see cref="UserDeviceStore"/> (enforced by <c>ReadPathTests</c>).
/// </summary>
public sealed class UserDevice
{
    public const int MaxNameLength = 80;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public NodeDeviceKind Kind { get; set; } = NodeDeviceKind.Personal;
    public LanBridgeScope? BridgeScope { get; set; }
    public WorkspaceHostScope? HostScope { get; set; }
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string TokenPrefix { get; set; } = "";
    public string? Os { get; set; }
    public string? Arch { get; set; }
    public string? ClientVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    [Version]
    public Guid Version { get; set; }

    public bool IsActive => RevokedAt is null;
}

/// <summary>
/// Single-use, 5-minute Settings-initiated pairing code keyed by SHA-256 hash so raw codes are never persisted.
/// Read only through <see cref="UserDeviceStore"/> (enforced by <c>ReadPathTests</c>).
/// </summary>
public sealed class DevicePairingCode
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>SHA-256 hex digest of the normalized pairing code.</summary>
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public NodeDeviceKind Kind { get; set; } = NodeDeviceKind.Personal;
    public LanBridgeScope? InitialBridgeScope { get; set; }
    public WorkspaceHostScope? InitialHostScope { get; set; }
    public string? SuggestedName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }

    [Version]
    public Guid Version { get; set; }

    public bool IsUsableAt(DateTimeOffset now) => UsedAt is null && now < ExpiresAt;
}
