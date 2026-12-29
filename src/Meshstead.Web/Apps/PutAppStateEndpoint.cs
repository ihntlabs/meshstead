using System.Text;
using System.Text.Json;
using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Apps;

public sealed record PutAppStateRequest(JsonElement Value);

public static class PutAppStateEndpoint
{
    public sealed record StateWriteContext(MeshsteadApp App, AppStateDocument? Existing, int ExistingCount);

    public static async Task<(ProblemDetails, StateWriteContext?)> LoadAsync(
        Guid appId,
        string key,
        [NotBody] Person caller,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerId = new PersonId(caller.Id);
        var app = await apps.GetByIdAsync(caller.OrgId, appId, ct);
        if (app is null || !AppAccess.CanRead(app, callerId, org))
            return (Refusals.NotFound(), null);

        if (!AppAccess.CanWriteData(app, callerId, org))
            return (Refusals.Forbidden(), null);

        var existing = AppStateDocument.IsValidKey(key)
            ? await apps.GetStateAsync(app.Id, key, ct)
            : null;
        var count = existing is null ? await apps.CountStateAsync(app.Id, ct) : 0;

        return (WolverineContinue.NoProblems, new StateWriteContext(app, existing, count));
    }

    public static ProblemDetails Validate(
        string key,
        PutAppStateRequest? cmd,
        [NotBody] StateWriteContext context)
    {
        if (!AppStateDocument.IsValidKey(key))
            return Refusals.BadRequest("State key must be 1 to 64 characters of letters, digits, '.', '_', ':', or '-'.");

        if (cmd is null || cmd.Value.ValueKind == JsonValueKind.Undefined)
            return Refusals.BadRequest("A JSON value is required.");

        var raw = cmd.Value.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > AppStateDocument.MaxValueBytes)
            return Refusals.BadRequest($"State value exceeds the {AppStateDocument.MaxValueBytes / 1024} KiB limit.");

        if (context.Existing is null && context.ExistingCount >= AppStateDocument.MaxKeysPerApp)
            return Refusals.Conflict($"This app has reached the maximum of {AppStateDocument.MaxKeysPerApp} stored keys.");

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/apps/{appId:guid}/state/{key}")]
    public static (AppStateEntryView, IStorageAction<AppStateDocument>) Put(
        string key,
        PutAppStateRequest cmd,
        [NotBody] Person caller,
        [NotBody] StateWriteContext context,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var doc = context.Existing ?? new AppStateDocument
        {
            Id = Guid.NewGuid(),
            OrgId = context.App.OrgId,
            AppId = context.App.Id,
            Key = key,
        };
        doc.ValueJson = cmd.Value.GetRawText();
        doc.UpdatedBy = caller.Id;
        doc.UpdatedAt = now;

        return (new AppStateEntryView(key, cmd.Value.Clone(), now), Storage.Store(doc));
    }
}
