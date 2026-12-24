using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Apps;

/// <summary>
/// <c>app_sql_query</c>: executes a single read-only SQLite query against a visible Meshstead App's
/// isolated database (<c>window.meshstead.db</c>).
/// </summary>
public sealed class AppSqlQueryTool : ITool
{
    public const string Name = AppToolNames.SqlQuery;

    private const string Schema =
        """{"type":"object","required":["app","sql"],"properties":{"app":{"type":"string","description":"App ID (GUID) or slug."},"sql":{"type":"string","maxLength":16384,"description":"Single read-only SQLite SELECT/PRAGMA statement. Use '?' for positional parameters."},"params":{"type":"array","maxItems":64,"description":"Optional positional parameter values bound to '?' placeholders."}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Run a single read-only SQL query against a visible Meshstead App's isolated SQLite database (window.meshstead.db). Returns columns, rows, rowCount, and truncated.",
        Schema,
        ToolEffect.Read,
        AppToolHelpers.StateTimeout,
        Group: ToolGroups.Apps);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var defaultVis = AppToolHelpers.ResultVisibility(ctx);
        if (!AppToolHelpers.TryReadSqlArguments(call.ArgumentsJson, out var appRef, out var sql, out var parameters, out _, out var parseError))
            return ToolResult.Fail(parseError!, defaultVis);

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var db = services.GetRequiredService<IDocumentStore>();

        MeshsteadApp? app;
        await using (var query = db.QuerySession())
        {
            app = await AppToolHelpers.ResolveVisibleAppAsync(new AppStore(query), ctx, org, appRef, ct);
        }

        if (app is null)
            return ToolResult.Fail($"App '{appRef}' was not found or is not accessible in this conversation.", defaultVis);

        var vis = AppToolHelpers.AppVisibility(app, ctx);
        var sqlite = services.GetRequiredService<AppSqliteService>();

        try
        {
            var result = await sqlite.QueryAsync(app.Id, sql, parameters, ct);
            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                app_id = app.Id,
                slug = app.Slug,
                columns = result.Columns,
                rows = result.Rows,
                rowCount = result.RowCount,
                truncated = result.Truncated,
            }, AppToolHelpers.JsonOptions), vis);
        }
        catch (AppSqlException ex)
        {
            return ToolResult.Fail(ex.Message, vis);
        }
    }
}
