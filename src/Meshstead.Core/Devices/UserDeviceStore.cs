using Marten;
using Marten.Services.BatchQuerying;

namespace Meshstead.Devices;

/// <summary>
/// The sole reader of <see cref="UserDevice"/> and <see cref="DevicePairingCode"/> documents
/// (enforced by <c>ReadPathTests</c>), applying org, person, and active-status scoping in one place.
/// </summary>
public sealed class UserDeviceStore(IQuerySession session)
{
    public async Task<IReadOnlyList<UserDevice>> ListActiveForPersonAsync(Guid orgId, Guid personId, CancellationToken ct)
    {
        var list = await session.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.RevokedAt == null && d.Kind == NodeDeviceKind.Personal)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
        return list;
    }

    /// <summary>Enqueues an active personal-device listing for <paramref name="personId"/> inside a caller's <see cref="IBatchedQuery"/>.</summary>
    public static Task<IReadOnlyList<UserDevice>> ListActiveForPerson(IBatchedQuery batch, Guid orgId, Guid personId) =>
        batch.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.RevokedAt == null && d.Kind == NodeDeviceKind.Personal)
            .OrderByDescending(d => d.CreatedAt)
            .ToList();

    /// <summary>Lists all active organization-scoped LAN bridge devices for <paramref name="orgId"/>.</summary>
    public async Task<IReadOnlyList<UserDevice>> ListActiveLanBridgesForOrgAsync(Guid orgId, CancellationToken ct)
    {
        var list = await session.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.RevokedAt == null && d.Kind == NodeDeviceKind.LanBridge)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
        return list;
    }

    /// <summary>Enqueues an active LAN-bridge listing for <paramref name="orgId"/> inside a caller's <see cref="IBatchedQuery"/>.</summary>
    public static Task<IReadOnlyList<UserDevice>> ListActiveLanBridgesForOrg(IBatchedQuery batch, Guid orgId) =>
        batch.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.RevokedAt == null && d.Kind == NodeDeviceKind.LanBridge)
            .OrderByDescending(d => d.CreatedAt)
            .ToList();

    /// <summary>Loads an active organization-scoped LAN bridge by ID, or <c>null</c> if missing, revoked, or not a LAN bridge.</summary>
    public async Task<UserDevice?> FindActiveLanBridgeAsync(Guid orgId, Guid deviceId, CancellationToken ct)
    {
        var device = await session.LoadAsync<UserDevice>(deviceId, ct);
        return FilterLanBridge(device, orgId);
    }

    /// <summary>Applies org, active-status, and <see cref="NodeDeviceKind.LanBridge"/> scoping to a device loaded via <see cref="FindById(IBatchedQuery, Guid)"/>.</summary>
    public static UserDevice? FilterLanBridge(UserDevice? device, Guid orgId) =>
        device is { RevokedAt: null, Kind: NodeDeviceKind.LanBridge } && device.OrgId == orgId ? device : null;

    /// <summary>Lists all active headless <see cref="NodeDeviceKind.WorkspaceHost"/> devices for <paramref name="orgId"/>.</summary>
    public async Task<IReadOnlyList<UserDevice>> ListActiveWorkspaceHostsForOrgAsync(Guid orgId, CancellationToken ct)
    {
        var list = await session.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.RevokedAt == null && d.Kind == NodeDeviceKind.WorkspaceHost)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
        return list;
    }

    /// <summary>Enqueues an active workspace-host listing for <paramref name="orgId"/> inside a caller's <see cref="IBatchedQuery"/>.</summary>
    public static Task<IReadOnlyList<UserDevice>> ListActiveWorkspaceHostsForOrg(IBatchedQuery batch, Guid orgId) =>
        batch.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.RevokedAt == null && d.Kind == NodeDeviceKind.WorkspaceHost)
            .OrderByDescending(d => d.CreatedAt)
            .ToList();

    /// <summary>Loads an active headless <see cref="NodeDeviceKind.WorkspaceHost"/> by ID, or <c>null</c> if missing, revoked, or another device kind.</summary>
    public async Task<UserDevice?> FindActiveWorkspaceHostAsync(Guid orgId, Guid deviceId, CancellationToken ct)
    {
        var device = await session.LoadAsync<UserDevice>(deviceId, ct);
        return FilterWorkspaceHost(device, orgId);
    }

    /// <summary>Applies org, active-status, and <see cref="NodeDeviceKind.WorkspaceHost"/> scoping to a device loaded via <see cref="FindById(IBatchedQuery, Guid)"/>.</summary>
    public static UserDevice? FilterWorkspaceHost(UserDevice? device, Guid orgId) =>
        device is { RevokedAt: null, Kind: NodeDeviceKind.WorkspaceHost } && device.OrgId == orgId ? device : null;

    /// <summary>Enqueues an org-wide active paired-device existence check inside a caller's <see cref="IBatchedQuery"/>.</summary>
    public static Task<bool> AnyActiveInOrg(IBatchedQuery batch, Guid orgId) =>
        batch.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.RevokedAt == null)
            .Any();

    /// <summary>Enqueues an owned-device lookup inside a caller's <see cref="IBatchedQuery"/>; use <see cref="FilterOwned"/> on the result.</summary>
    public static Task<UserDevice?> FindById(IBatchedQuery batch, Guid deviceId) =>
        batch.Load<UserDevice>(deviceId);

    /// <summary>Applies org, person, personal-kind, and active-status scoping to a device loaded via <see cref="FindById(IBatchedQuery, Guid)"/>.</summary>
    public static UserDevice? FilterOwned(UserDevice? device, Guid orgId, Guid personId) =>
        device is { RevokedAt: null, Kind: NodeDeviceKind.Personal } && device.OrgId == orgId && device.PersonId == personId ? device : null;

    /// <summary>Enqueues an active personal-device listing for person deactivation inside a caller's <see cref="IBatchedQuery"/>.</summary>
    public static Task<IReadOnlyList<UserDevice>> ListActiveForDeactivation(IBatchedQuery batch, Guid orgId, Guid personId) =>
        batch.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.RevokedAt == null && d.Kind == NodeDeviceKind.Personal)
            .ToList();

    public async Task<UserDevice?> FindOwnedAsync(Guid orgId, Guid personId, Guid deviceId, CancellationToken ct)
    {
        var device = await session.LoadAsync<UserDevice>(deviceId, ct);
        return FilterOwned(device, orgId, personId);
    }

    public async Task<UserDevice?> FindByIdAsync(Guid deviceId, CancellationToken ct) =>
        await session.LoadAsync<UserDevice>(deviceId, ct);

    public async Task<UserDevice?> FindActiveByTokenHashAsync(string tokenHash, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tokenHash)) return null;
        var device = await session.Query<UserDevice>()
            .FirstOrDefaultAsync(d => d.TokenHash == tokenHash, ct);
        return device is { RevokedAt: null } ? device : null;
    }

    public Task<DevicePairingCode?> FindPairingCodeByHashAsync(string codeHash, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(codeHash)
            ? Task.FromResult<DevicePairingCode?>(null)
            : session.LoadAsync<DevicePairingCode>(codeHash, ct);

    public async Task<IReadOnlyList<UserDevice>> ListActiveForDeactivationAsync(Guid orgId, Guid personId, CancellationToken ct)
    {
        var list = await session.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.RevokedAt == null && d.Kind == NodeDeviceKind.Personal)
            .ToListAsync(ct);
        return list;
    }

    /// <summary>Lists all personal companion devices (active or revoked) belonging to <paramref name="personId"/>, excluding org-wide bridges and workspace hosts.</summary>
    public async Task<IReadOnlyList<UserDevice>> ListPersonalForPersonAsync(Guid orgId, Guid personId, CancellationToken ct)
    {
        var list = await session.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.Kind == NodeDeviceKind.Personal)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
        return list;
    }

    /// <summary>Lists all personal companion devices (active or revoked) belonging to <paramref name="personId"/> for account erasure, excluding org-wide bridges and workspace hosts.</summary>
    public Task<IReadOnlyList<UserDevice>> ListPersonalForEraseAsync(Guid orgId, Guid personId, CancellationToken ct) =>
        ListPersonalForPersonAsync(orgId, personId, ct);
}
