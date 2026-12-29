using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Apps;

public sealed record UpdateAppRequest(
    string Name,
    string? Description,
    string? Icon,
    AppScopeKind ScopeKind,
    IReadOnlyList<Guid>? GroupIds,
    bool? ViewersCanEditData = null);

public static class UpdateAppEndpoint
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
            appId, caller, session, apps, snapshots, includeAllOrgGroups: true, ct);
        if (loaded is null)
            return (Refusals.NotFound(), null);

        if (!AppAccess.CanManage(loaded.App, new PersonId(caller.Id), loaded.Org))
            return (Refusals.Forbidden(), null);

        return (WolverineContinue.NoProblems, loaded);
    }

    public static ProblemDetails Validate(
        UpdateAppRequest? cmd,
        [NotBody] Person caller,
        [NotBody] AppViewMapper.LoadedApp loaded)
    {
        if (cmd is null)
            return Refusals.BadRequest("App update payload is required.");

        var name = cmd.Name?.Trim() ?? "";
        if (name.Length is 0 or > MeshsteadApp.MaxNameLength)
            return Refusals.BadRequest($"App name must be 1 to {MeshsteadApp.MaxNameLength} characters.");

        var description = cmd.Description?.Trim() ?? "";
        if (description.Length > MeshsteadApp.MaxDescriptionLength)
            return Refusals.BadRequest($"App description can be at most {MeshsteadApp.MaxDescriptionLength} characters.");

        if (!Enum.IsDefined(cmd.ScopeKind))
            return Refusals.BadRequest("Invalid app scope.");

        if (cmd.ScopeKind == AppScopeKind.Group)
        {
            var groupIds = (cmd.GroupIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
            if (groupIds.Count == 0)
                return Refusals.BadRequest("Select at least one group when sharing with a group.");

            if (groupIds.Any(gid => !AppAccess.GroupExists(gid, loaded.Org)))
                return Refusals.BadRequest("One or more selected groups do not exist.");

            if (!AppAccess.CanSetScope(cmd.ScopeKind, groupIds, new PersonId(caller.Id), loaded.Org))
                return Refusals.Forbidden();
        }
        else if (!AppAccess.CanSetScope(cmd.ScopeKind, [], new PersonId(caller.Id), loaded.Org))
        {
            return Refusals.Forbidden();
        }

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/apps/{appId:guid}")]
    public static (AppDetailView, Update<MeshsteadApp>) Put(
        UpdateAppRequest cmd,
        [NotBody] Person caller,
        [NotBody] AppViewMapper.LoadedApp loaded,
        TimeProvider clock)
    {
        var app = loaded.App;
        app.Name = cmd.Name.Trim();
        app.Description = cmd.Description?.Trim() ?? "";
        if (cmd.Icon is not null)
            app.Icon = MeshsteadApp.NormalizeIcon(cmd.Icon);
        var scopeChanged = app.ScopeKind != cmd.ScopeKind;
        app.ScopeKind = cmd.ScopeKind;
        app.GroupIds = cmd.ScopeKind == AppScopeKind.Group
            ? [.. (cmd.GroupIds ?? []).Where(id => id != Guid.Empty).Distinct()]
            : [];
        app.ViewersCanEditData = app.ScopeKind == AppScopeKind.Personal
            ? false
            : cmd.ViewersCanEditData ?? (scopeChanged ? false : app.ViewersCanEditData);
        app.UpdatedAt = clock.GetUtcNow();

        var detail = AppViewMapper.ToDetail(app, new PersonId(caller.Id), loaded.Org, loaded.OwnerName, loaded.GroupNames);
        return (detail, Storage.Update(app));
    }
}
