using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;

namespace Meshstead.Web.Apps;

public sealed record AppSummaryView(
    Guid Id,
    string Slug,
    string Name,
    string Description,
    string Icon,
    AppScopeKind ScopeKind,
    bool ViewersCanEditData,
    Guid OwnerPersonId,
    string OwnerName,
    IReadOnlyList<Guid> GroupIds,
    IReadOnlyList<string> GroupNames,
    int CurrentVersion,
    long BundleBytes,
    bool CanManage,
    bool CanWriteData,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AppVersionView(
    int Version,
    long BundleBytes,
    string BundleSha256,
    string? ChangeNote,
    Guid PublishedByPersonId,
    string? PublishedByAgentId,
    DateTimeOffset PublishedAt)
{
    public static AppVersionView Of(AppVersionRecord v) => new(
        v.Version,
        v.BundleBytes,
        v.BundleSha256,
        v.ChangeNote,
        v.PublishedByPersonId,
        v.PublishedByAgentId,
        v.PublishedAt);
}

public sealed record AppDetailView(
    Guid Id,
    string Slug,
    string Name,
    string Description,
    string Icon,
    AppScopeKind ScopeKind,
    bool ViewersCanEditData,
    Guid OwnerPersonId,
    string OwnerName,
    IReadOnlyList<Guid> GroupIds,
    IReadOnlyList<string> GroupNames,
    int CurrentVersion,
    long BundleBytes,
    string BundleSha256,
    bool CanManage,
    bool CanWriteData,
    Guid? SourceRoomId,
    string? SourceAgentId,
    string? SourceWorkspacePath,
    IReadOnlyList<AppVersionView> Versions,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AppBundleView(string Html, int Version, string Sha256);

public sealed record AppStateView(IReadOnlyDictionary<string, JsonElement> Entries);

public sealed record AppStateEntryView(string Key, JsonElement Value, DateTimeOffset UpdatedAt);

public sealed record AppFileView(
    Guid Id,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Sha256,
    Guid UploadedBy,
    DateTimeOffset CreatedAt)
{
    public static AppFileView Of(AppFileDocument doc) => new(
        doc.Id,
        doc.FileName,
        doc.ContentType,
        doc.SizeBytes,
        doc.Sha256,
        doc.UploadedBy,
        doc.CreatedAt);
}

public sealed record AppStorageLimitsView(
    long MaxDatabaseBytes,
    int MaxFileBytes,
    int MaxFilesPerApp,
    long MaxTotalFileBytesPerApp)
{
    public static AppStorageLimitsView Of(AppStorageSettings s) => new(
        s.MaxDatabaseBytes,
        s.MaxFileBytes,
        s.MaxFilesPerApp,
        s.MaxTotalFileBytesPerApp);
}

public static class AppViewMapper
{
    public sealed record LoadedApp(
        MeshsteadApp App,
        OrgSnapshot Org,
        string OwnerName,
        IReadOnlyDictionary<Guid, string> GroupNames);

    public static AppSummaryView ToSummary(
        MeshsteadApp app,
        PersonId caller,
        OrgSnapshot org,
        IReadOnlyDictionary<Guid, string> ownerNames,
        IReadOnlyDictionary<Guid, string> groupNames) => new(
        app.Id,
        app.Slug,
        app.Name,
        app.Description,
        app.Icon,
        app.ScopeKind,
        app.ViewersCanEditData,
        app.OwnerPersonId,
        ownerNames.TryGetValue(app.OwnerPersonId, out var ownerName) ? ownerName : "Unknown",
        app.GroupIds,
        ResolveGroupNames(app.GroupIds, groupNames),
        app.CurrentVersion,
        app.BundleBytes,
        AppAccess.CanManage(app, caller, org),
        AppAccess.CanWriteData(app, caller, org),
        app.CreatedAt,
        app.UpdatedAt);

    public static AppDetailView ToDetail(
        MeshsteadApp app,
        PersonId caller,
        OrgSnapshot org,
        string ownerName,
        IReadOnlyDictionary<Guid, string> groupNames) => new(
        app.Id,
        app.Slug,
        app.Name,
        app.Description,
        app.Icon,
        app.ScopeKind,
        app.ViewersCanEditData,
        app.OwnerPersonId,
        ownerName,
        app.GroupIds,
        ResolveGroupNames(app.GroupIds, groupNames),
        app.CurrentVersion,
        app.BundleBytes,
        app.BundleSha256,
        AppAccess.CanManage(app, caller, org),
        AppAccess.CanWriteData(app, caller, org),
        app.SourceRoomId,
        app.SourceAgentId,
        app.SourceWorkspacePath,
        [.. app.Versions.OrderByDescending(v => v.Version).Select(AppVersionView.Of)],
        app.CreatedAt,
        app.UpdatedAt);

    public static async Task<LoadedApp?> LoadAppContextAsync(
        Guid appId,
        Person caller,
        IQuerySession session,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        bool includeAllOrgGroups,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var app = await apps.GetByIdForViewerAsync(caller.OrgId, appId, new PersonId(caller.Id), org, ct);
        if (app is null) return null;

        var batch = session.CreateBatchQuery();
        var ownerTask = batch.Load<Person>(app.OwnerPersonId);
        var orgGroupsTask = includeAllOrgGroups
            ? batch.Query<OrgGroup>().Where(g => g.OrgId == caller.OrgId).ToList()
            : null;
        var appGroupsTask = !includeAllOrgGroups && app.GroupIds.Count > 0
            ? batch.LoadMany<OrgGroup>().ById([.. app.GroupIds])
            : null;
        await batch.Execute(ct);

        var owner = await ownerTask;
        var ownerName = owner is not null && owner.OrgId == caller.OrgId ? owner.DisplayName : "Unknown";

        IReadOnlyDictionary<Guid, string> groupNames;
        if (orgGroupsTask is not null)
        {
            var groups = await orgGroupsTask;
            groupNames = groups.ToDictionary(g => g.Id, g => g.Name);
        }
        else if (appGroupsTask is not null)
        {
            var groups = await appGroupsTask;
            groupNames = groups.Where(g => g is not null && g.OrgId == caller.OrgId)
                .ToDictionary(g => g.Id, g => g.Name);
        }
        else
        {
            groupNames = new Dictionary<Guid, string>();
        }

        return new LoadedApp(app, org, ownerName, groupNames);
    }

    private static IReadOnlyList<string> ResolveGroupNames(
        IReadOnlyList<Guid> groupIds,
        IReadOnlyDictionary<Guid, string> groupNames) =>
        [.. groupIds.Select(id => groupNames.TryGetValue(id, out var name) ? name : "").Where(n => n.Length > 0)];
}
