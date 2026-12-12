using Marten;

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

    public async Task<UserDevice?> FindOwnedAsync(Guid orgId, Guid personId, Guid deviceId, CancellationToken ct)
    {
        var device = await session.LoadAsync<UserDevice>(deviceId, ct);
        if (device is null || device.OrgId != orgId || device.PersonId != personId || device.RevokedAt is not null)
            return null;
        return device;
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
