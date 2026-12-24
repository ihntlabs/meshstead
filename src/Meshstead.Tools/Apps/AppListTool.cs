using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Apps;

/// <summary>
/// <c>app_list</c>: lists Meshstead Apps usable by everyone in the current turn's audience.
/// </summary>
public sealed class AppListTool : ITool
{
    public const string Name = AppToolNames.List;

    public ToolDefinition Definition { get; } = new(
        Name,
        "List Meshstead Apps usable in this conversation (id, slug, name, description, icon, scope, version, source_workspace_path, and /apps/<id> URL).",
        """{"type":"object","properties":{}}""",
        ToolEffect.Read,
        AppToolHelpers.StateTimeout,
        Group: ToolGroups.Apps);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = AppToolHelpers.ResultVisibility(ctx);
        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var db = services.GetRequiredService<IDocumentStore>();

        await using var query = db.QuerySession();
        var all = await query.Query<MeshsteadApp>()
            .Where(a => a.OrgId == ctx.Org.Value)
            .OrderByDescending(a => a.UpdatedAt)
            .ToListAsync(ct);

        var visible = all
            .Where(a => AppAccess.UsableInTurn(a, ctx, org))
            .Select(a => new
            {
                id = a.Id,
                slug = a.Slug,
                name = a.Name,
                description = a.Description,
                icon = a.Icon,
                scope = AppToolHelpers.ScopeToString(a.ScopeKind),
                version = a.CurrentVersion,
                can_manage = AppAccess.CanManage(a, ctx.Speaker, org),
                source_workspace_path = a.SourceWorkspacePath,
                url = AppToolHelpers.AppUrl(a.Id),
                updated_at = a.UpdatedAt,
            })
            .ToList();

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            count = visible.Count,
            apps = visible,
        }, AppToolHelpers.JsonOptions), vis);
    }
}
