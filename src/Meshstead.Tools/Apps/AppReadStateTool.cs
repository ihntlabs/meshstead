using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Apps;

/// <summary>
/// <c>app_read_state</c>: reads one key or all keys from a visible Meshstead App's shared JSON key-value store.
/// </summary>
public sealed class AppReadStateTool : ITool
{
    public const string Name = AppToolNames.ReadState;

    private const string Schema =
        """{"type":"object","required":["app"],"properties":{"app":{"type":"string","description":"App ID (GUID) or slug."},"key":{"type":"string","maxLength":64,"description":"Optional state key (letters, digits, '.', '_', ':', '-'). Omit to read all keys."}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read one key or all keys from a visible Meshstead App's shared JSON key-value store (window.meshstead.storage).",
        Schema,
        ToolEffect.Read,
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

        if (!McpManagementHelpers.TryGetOptionalString(root, "key", out var key, out var keyErr))
            return ToolResult.Fail(keyErr!, defaultVis);

        if (key is not null && !AppStateDocument.IsValidKey(key))
            return ToolResult.Fail("State key must be 1 to 64 characters of letters, digits, '.', '_', ':', or '-'.", defaultVis);

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var db = services.GetRequiredService<IDocumentStore>();

        await using var query = db.QuerySession();
        var store = new AppStore(query);
        var app = await AppToolHelpers.ResolveVisibleAppAsync(store, ctx, org, appRef, ct);
        if (app is null)
            return ToolResult.Fail($"App '{appRef}' was not found or is not accessible in this conversation.", defaultVis);

        var vis = AppToolHelpers.AppVisibility(app, ctx);
        if (key is not null)
        {
            var entry = await store.GetStateAsync(app.Id, key, ct);
            if (entry is null)
            {
                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    app_id = app.Id,
                    slug = app.Slug,
                    key,
                    found = false,
                    value = (JsonElement?)null,
                }, AppToolHelpers.JsonOptions), vis);
            }

            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                app_id = app.Id,
                slug = app.Slug,
                key = entry.Key,
                found = true,
                value = ParseStoredJson(entry.ValueJson),
                updated_at = entry.UpdatedAt,
            }, AppToolHelpers.JsonOptions), vis);
        }

        var entries = await store.ListStateAsync(app.Id, ct);
        var map = new Dictionary<string, JsonElement>(entries.Count, StringComparer.Ordinal);
        foreach (var entry in entries)
            map[entry.Key] = ParseStoredJson(entry.ValueJson);

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            app_id = app.Id,
            slug = app.Slug,
            count = map.Count,
            entries = map,
        }, AppToolHelpers.JsonOptions), vis);
    }

    private static JsonElement ParseStoredJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(json);
        }
    }
}
