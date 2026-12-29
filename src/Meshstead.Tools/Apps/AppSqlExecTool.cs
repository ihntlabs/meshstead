using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Apps;

/// <summary>
/// <c>app_sql_exec</c>: executes transactional SQLite DDL/DML against a visible Meshstead App's
/// isolated database (<c>window.meshstead.db</c>). Allowed in interactive turns and scheduled Arrival Jobs,
/// with fail-closed secret hygiene checking across both SQL text and bound parameters.
/// </summary>
public sealed class AppSqlExecTool(AppStorageSettings? storageSettings = null) : ITool
{
    public const string Name = AppToolNames.SqlExec;

    private const string Schema =
        """{"type":"object","required":["app","sql"],"properties":{"app":{"type":"string","description":"App ID (GUID) or slug."},"sql":{"type":"string","maxLength":16384,"description":"SQLite DDL/DML statement(s) run inside a transaction. Use '?' for positional parameters."},"params":{"type":"array","maxItems":64,"description":"Optional positional parameter values bound to '?' placeholders."}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        $"Run transactional SQLite DDL/DML against a visible Meshstead App's isolated database (window.meshstead.db; {AppStorageSettings.FormatBytes((storageSettings ?? new AppStorageSettings()).MaxDatabaseBytes)} limit). Works in interactive turns and scheduled jobs.",
        Schema,
        ToolEffect.Write,
        AppToolHelpers.StateTimeout,
        Group: ToolGroups.Apps);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var defaultVis = AppToolHelpers.ResultVisibility(ctx);
        if (!AppToolHelpers.TryReadSqlArguments(call.ArgumentsJson, out var appRef, out var sql, out var parameters, out var paramsRawJson, out var parseError))
            return ToolResult.Fail(parseError!, defaultVis);

        var valuesToCheck = new List<string> { sql };
        if (paramsRawJson is not null)
            valuesToCheck.Add(paramsRawJson);
        if (parameters is not null)
        {
            foreach (var p in parameters)
            {
                if (p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } str)
                    valuesToCheck.Add(str);
            }
        }

        var secretStatus = await AppToolHelpers.CheckForKnownSecretsAsync(services, valuesToCheck, ct);
        if (secretStatus == SecretCheckStatus.Unavailable)
            return ToolResult.Fail("Unable to verify secret hygiene before writing to the app database.", defaultVis);
        if (secretStatus == SecretCheckStatus.ContainsSecret)
        {
            return ToolResult.Fail(
                "Refused: SQL statement or parameters contain a protected secret and cannot be stored in the app database.",
                defaultVis);
        }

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
        if (!AppAccess.CanWriteData(app, ctx.Speaker, org))
            return ToolResult.Fail($"You are not authorized to edit data for app '{app.Slug}'.", vis);

        var sqlite = services.GetRequiredService<AppSqliteService>();

        try
        {
            var result = await sqlite.ExecAsync(
                app.Id,
                sql,
                parameters,
                ct,
                allowSchemaChanges: AppAccess.CanManage(app, ctx.Speaker, org));
            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                app_id = app.Id,
                slug = app.Slug,
                rowsAffected = result.RowsAffected,
                lastInsertRowId = result.LastInsertRowId,
            }, AppToolHelpers.JsonOptions), vis);
        }
        catch (AppSqlException ex)
        {
            return ToolResult.Fail(ex.Message, vis);
        }
    }
}
