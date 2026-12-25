using Marten;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Apps;

public sealed record RollbackAppVersionRequest(int Version);

public static class RollbackAppVersionEndpoint
{
    public static async Task<(ProblemDetails, AppViewMapper.LoadedApp?)> LoadAsync(
        Guid appId,
        [NotBody] Person caller,
        IQuerySession session,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var loaded = await AppViewMapper.LoadAppContextAsync(
            appId, caller, session, apps, snapshots, includeAllOrgGroups: false, ct);
        if (loaded is null)
            return (Refusals.NotFound(), null);

        if (!AppAccess.CanManage(loaded.App, new PersonId(caller.Id), loaded.Org))
            return (Refusals.Forbidden(), null);

        return (WolverineContinue.NoProblems, loaded);
    }

    public static async Task<ProblemDetails> ValidateAsync(
        RollbackAppVersionRequest? cmd,
        [NotBody] AppViewMapper.LoadedApp loaded,
        IArtifactFileStore files,
        CancellationToken ct)
    {
        if (cmd is null || cmd.Version <= 0)
            return Refusals.BadRequest("A valid version number is required.");

        var target = loaded.App.Versions.FirstOrDefault(v => v.Version == cmd.Version);
        if (target is null)
            return Refusals.BadRequest("That version is not available for rollback.");

        if (!ArtifactIds.IsValid(target.ArtifactId))
            return Refusals.Conflict("The bundle for that version is no longer available.");

        await using var stream = await files.OpenReadAsync(loaded.App.Id, target.ArtifactId, ct);
        if (stream is null)
            return Refusals.Conflict("The bundle for that version is no longer available.");

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/apps/{appId:guid}/rollback")]
    public static (AppDetailView, Update<MeshsteadApp>) Post(
        RollbackAppVersionRequest cmd,
        [NotBody] Person caller,
        [NotBody] AppViewMapper.LoadedApp loaded,
        TimeProvider clock)
    {
        var app = loaded.App;
        var target = app.Versions.First(v => v.Version == cmd.Version);
        var now = clock.GetUtcNow();
        var nextVersion = app.CurrentVersion + 1;

        app.CurrentVersion = nextVersion;
        app.CurrentArtifactId = target.ArtifactId;
        app.BundleBytes = target.BundleBytes;
        app.BundleSha256 = target.BundleSha256;
        app.UpdatedAt = now;
        app.Versions.Add(new AppVersionRecord
        {
            Version = nextVersion,
            ArtifactId = target.ArtifactId,
            BundleBytes = target.BundleBytes,
            BundleSha256 = target.BundleSha256,
            ChangeNote = $"Rolled back to v{target.Version}",
            PublishedByPersonId = caller.Id,
            PublishedAt = now,
        });
        MeshsteadApp.TrimVersions(app.Versions);

        var detail = AppViewMapper.ToDetail(app, new PersonId(caller.Id), loaded.Org, loaded.OwnerName, loaded.GroupNames);
        return (detail, Storage.Update(app));
    }
}
