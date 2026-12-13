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
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.RevokedAt == null)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
        return list;
    }

    /// <summary>Enqueues an active-device listing for <paramref name="personId"/> inside a caller's <see cref="IBatchedQuery"/>.</summary>
    public static Task<IReadOnlyList<UserDevice>> ListActiveForPerson(IBatchedQuery batch, Guid orgId, Guid personId) =>
        batch.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.RevokedAt == null)
            .OrderByDescending(d => d.CreatedAt)
            .ToList();

    /// <summary>Enqueues an org-wide active paired-device existence check inside a caller's <see cref="IBatchedQuery"/>.</summary>
    public static Task<bool> AnyActiveInOrg(IBatchedQuery batch, Guid orgId) =>
        batch.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.RevokedAt == null)
            .Any();

    /// <summary>Enqueues an owned-device lookup inside a caller's <see cref="IBatchedQuery"/>; use <see cref="FilterOwned"/> on the result.</summary>
    public static Task<UserDevice?> FindById(IBatchedQuery batch, Guid deviceId) =>
        batch.Load<UserDevice>(deviceId);

    /// <summary>Applies org, person, and active-status scoping to a device loaded via <see cref="FindById(IBatchedQuery, Guid)"/>.</summary>
    public static UserDevice? FilterOwned(UserDevice? device, Guid orgId, Guid personId) =>
        device is { RevokedAt: null } && device.OrgId == orgId && device.PersonId == personId ? device : null;

    /// <summary>Enqueues an active-device listing for person deactivation inside a caller's <see cref="IBatchedQuery"/>.</summary>
    public static Task<IReadOnlyList<UserDevice>> ListActiveForDeactivation(IBatchedQuery batch, Guid orgId, Guid personId) =>
        batch.Query<UserDevice>()
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.RevokedAt == null)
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
            .Where(d => d.OrgId == orgId && d.PersonId == personId && d.RevokedAt == null)
            .ToListAsync(ct);
        return list;
    }
}
