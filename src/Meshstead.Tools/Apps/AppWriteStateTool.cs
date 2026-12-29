using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Apps;

/// <summary>
/// <c>app_write_state</c>: sets or deletes a key in a visible Meshstead App's shared JSON key-value store.
/// Intentionally allowed in both interactive turns and scheduled Arrival Jobs so jobs can refresh dashboards.
/// </summary>
public sealed class AppWriteStateTool(TimeProvider clock) : ITool
{
    public const string Name = AppToolNames.WriteState;

    private const string Schema =
        """{"type":"object","required":["app","key"],"properties":{"app":{"type":"string","description":"App ID (GUID) or slug."},"key":{"type":"string","maxLength":64,"description":"State key (1–64 chars of letters, digits, '.', '_', ':', '-')."},"value":{"description":"JSON value to store (<= 64 KiB serialized UTF-8). Required unless delete is true."},"delete":{"type":"boolean","description":"Set true to delete the key instead of setting a value."}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Set or delete a key in a visible Meshstead App's shared JSON key-value store (window.meshstead.storage; max 200 keys × 64 KiB). Works in interactive turns and scheduled jobs so jobs can refresh dashboards.",
        Schema,
        ToolEffect.Write,
        AppToolHelpers.StateTimeout,
        Group: ToolGroups.Apps);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var defaultVis = AppToolHelpers.ResultVisibility(ctx);
        if (!McpManagementHelpers.TryParseObject(call.ArgumentsJson, out var root, out var parseError))
            return ToolResult.Fail(parseError!, defaultVis);

        if (!McpManagementHelpers.TryGetOptionalString(root, "app", out var appRef, out var appErr) || appRef is null)
            return ToolResult.Fail(appErr ?? "Parameter \"app\" is required.", defaultVis);

        if (!McpManagementHelpers.TryGetOptionalString(root, "key", out var key, out var keyErr) || key is null)
            return ToolResult.Fail(keyErr ?? "Parameter \"key\" is required.", defaultVis);

        if (!AppStateDocument.IsValidKey(key))
            return ToolResult.Fail("State key must be 1 to 64 characters of letters, digits, '.', '_', ':', or '-'.", defaultVis);

        if (!McpManagementHelpers.TryGetOptionalBool(root, "delete", defaultValue: false, out var delete, out var delErr))
            return ToolResult.Fail(delErr!, defaultVis);

        string? valueJson = null;
        var valueBytes = 0;
        if (!delete)
        {
            if (!root.TryGetProperty("value", out var valueEl) || valueEl.ValueKind == JsonValueKind.Undefined)
                return ToolResult.Fail("Parameter \"value\" is required unless \"delete\" is true.", defaultVis);

            valueJson = valueEl.GetRawText();
            valueBytes = Encoding.UTF8.GetByteCount(valueJson);
            if (valueBytes > AppStateDocument.MaxValueBytes)
                return ToolResult.Fail($"State value exceeds the {AppStateDocument.MaxValueBytes / 1024} KiB limit.", defaultVis);

            HeldSecrets held;
            try
            {
                var listed = new List<string>();
                foreach (var source in services.GetServices<IKnownSecrets>())
                {
                    var items = await source.ListAsync(ct);
                    listed.AddRange(source.ForContent(items));
                }
                held = HeldSecrets.Of(listed);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return ToolResult.Fail("Unable to verify secret hygiene before writing app state.", defaultVis);
            }

            SecretForms.ScrubContent(valueJson, held, out var secretHits);
            if (secretHits > 0)
            {
                return ToolResult.Fail(
                    "Refused: state value contains a protected secret and cannot be stored in app state.",
                    defaultVis);
            }
        }

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var db = services.GetRequiredService<IDocumentStore>();

        try
        {
            await using var session = db.LightweightSession();
            var store = new AppStore(session);
            var app = await AppToolHelpers.ResolveVisibleAppAsync(store, ctx, org, appRef, ct);
            if (app is null)
                return ToolResult.Fail($"App '{appRef}' was not found or is not accessible in this conversation.", defaultVis);

            var vis = AppToolHelpers.AppVisibility(app, ctx);
            if (!AppAccess.CanWriteData(app, ctx.Speaker, org))
                return ToolResult.Fail($"You are not authorized to edit data for app '{app.Slug}'.", vis);

            var existing = await store.GetStateAsync(app.Id, key, ct);

            if (delete)
            {
                if (existing is not null)
                {
                    session.Delete(existing);
                    await session.SaveChangesAsync(ct);
                }

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    app_id = app.Id,
                    slug = app.Slug,
                    key,
                    deleted = existing is not null,
                }, AppToolHelpers.JsonOptions), vis);
            }

            if (existing is null)
            {
                var count = await store.CountStateAsync(app.Id, ct);
                if (count >= AppStateDocument.MaxKeysPerApp)
                {
                    return ToolResult.Fail(
                        $"This app has reached the maximum of {AppStateDocument.MaxKeysPerApp} stored keys.",
                        vis);
                }
            }

            var now = clock.GetUtcNow();
            var doc = existing ?? new AppStateDocument
            {
                Id = Guid.NewGuid(),
                OrgId = app.OrgId,
                AppId = app.Id,
                Key = key,
            };
            doc.ValueJson = valueJson!;
            doc.UpdatedBy = ctx.Speaker.Value;
            doc.UpdatedAt = now;

            session.Store(doc);
            await session.SaveChangesAsync(ct);

            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                app_id = app.Id,
                slug = app.Slug,
                key,
                value_bytes = valueBytes,
                updated_at = now,
            }, AppToolHelpers.JsonOptions), vis);
        }
        catch (Exception ex) when (StoreRaces.IsLostRace(ex))
        {
            return ToolResult.Fail($"State key '{key}' was modified concurrently. Please try again.", defaultVis);
        }
    }
}
