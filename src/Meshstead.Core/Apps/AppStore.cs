using Marten;
using Meshstead.Orgs;

namespace Meshstead.Apps;

/// <summary>Shared Marten queries for <see cref="MeshsteadApp"/> and <see cref="AppStateDocument"/>.</summary>
public sealed class AppStore(IQuerySession session)
{
    public const string SlugUniqueIndex = "idx_meshstead_apps_org_slug";
    public const string StateKeyUniqueIndex = "idx_app_state_app_key";

    public async Task<MeshsteadApp?> GetByIdAsync(Guid orgId, Guid appId, CancellationToken ct)
    {
        var app = await session.LoadAsync<MeshsteadApp>(appId, ct);
        return app is not null && app.OrgId == orgId ? app : null;
    }

    public async Task<MeshsteadApp?> GetByIdForViewerAsync(
        Guid orgId,
        Guid appId,
        PersonId viewer,
        OrgSnapshot org,
        CancellationToken ct)
    {
        var app = await GetByIdAsync(orgId, appId, ct);
        return app is not null && AppAccess.CanRead(app, viewer, org) ? app : null;
    }

    public async Task<MeshsteadApp?> GetBySlugAsync(Guid orgId, string slug, CancellationToken ct) =>
        await session.Query<MeshsteadApp>()
            .Where(a => a.OrgId == orgId && a.Slug == slug)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<MeshsteadApp>> ListVisibleAsync(
        Guid orgId,
        PersonId viewer,
        OrgSnapshot org,
        CancellationToken ct)
    {
        if (!org.People.ContainsKey(viewer)) return [];
        var all = await session.Query<MeshsteadApp>()
            .Where(a => a.OrgId == orgId)
            .OrderByDescending(a => a.UpdatedAt)
            .ToListAsync(ct);
        return [.. all.Where(a => AppAccess.CanRead(a, viewer, org))];
    }

    public async Task<IReadOnlyList<AppStateDocument>> ListStateAsync(Guid appId, CancellationToken ct) =>
        await session.Query<AppStateDocument>()
            .Where(d => d.AppId == appId)
            .OrderBy(d => d.Key)
            .ToListAsync(ct);

    public async Task<AppStateDocument?> GetStateAsync(Guid appId, string key, CancellationToken ct) =>
        await session.Query<AppStateDocument>()
            .Where(d => d.AppId == appId && d.Key == key)
            .FirstOrDefaultAsync(ct);

    public async Task<int> CountStateAsync(Guid appId, CancellationToken ct) =>
        await session.Query<AppStateDocument>()
            .CountAsync(d => d.AppId == appId, ct);

    public async Task<IReadOnlyList<AppFileDocument>> ListFilesAsync(Guid appId, CancellationToken ct) =>
        await session.Query<AppFileDocument>()
            .Where(d => d.AppId == appId)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);

    public async Task<AppFileDocument?> GetFileAsync(Guid appId, Guid fileId, CancellationToken ct)
    {
        var doc = await session.LoadAsync<AppFileDocument>(fileId, ct);
        return doc is not null && doc.AppId == appId ? doc : null;
    }
}
