using Marten;
using Meshstead.Agents;
using Meshstead.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// <c>tool_search</c>: searches and unlocks deferred MCP tools enabled on the calling agent so large MCP catalogs
/// do not bloat the system/tool-schema prompt until needed.
/// </summary>
public sealed class ToolSearchTool : ITool
{
    public const string Name = McpToolSearch.ToolName;

    private static readonly string Schema = $$"""
        {
          "type": "object",
          "properties": {
            "query": {
              "type": "string",
              "description": "Keywords, tool name, or capability to search for (leave empty or '*' to browse available MCP tools)."
            },
            "server": {
              "type": "string",
              "description": "Optional MCP server slug or name to narrow results."
            },
            "limit": {
              "type": "integer",
              "minimum": 1,
              "maximum": {{McpToolSearch.MaxLimit}},
              "description": "Maximum number of matching tools to return (1–{{McpToolSearch.MaxLimit}}, default {{McpToolSearch.DefaultLimit}})."
            }
          },
          "additionalProperties": false
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Search and unlock deferred MCP tools enabled for this agent by keyword or server name. Returns full descriptions and parameter schemas and makes matched tools callable on the next step.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(10),
        Group: McpManagementHelpers.Group);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = McpManagementHelpers.ResultVisibility(ctx);
        if (!McpManagementHelpers.TryParseObject(call.ArgumentsJson, out var root, out var parseErr))
            return ToolResult.Fail(parseErr!, vis);
        if (!McpManagementHelpers.TryGetOptionalString(root, "query", out var query, out var qErr))
            return ToolResult.Fail(qErr!, vis);
        if (!McpManagementHelpers.TryGetOptionalString(root, "server", out var serverFilter, out var sErr))
            return ToolResult.Fail(sErr!, vis);
        if (!McpManagementHelpers.TryGetOptionalInt(root, "limit", McpToolSearch.DefaultLimit, 1, McpToolSearch.MaxLimit, out var limit, out var lErr))
            return ToolResult.Fail(lErr!, vis);

        var db = services.GetRequiredService<IDocumentStore>();
        AgentDefinition? agent;
        await using (var q = db.QuerySession())
            agent = await q.LoadAsync<AgentDefinition>(ctx.Agent.Value, ct);

        if (agent is null || agent.OrgId != ctx.Org.Value)
            return ToolResult.Fail($"Agent \"{ctx.Agent.Value}\" was not found in this org.", vis);

        var wanted = agent.Tools.ToHashSet(StringComparer.Ordinal);
        var servers = await services.GetRequiredService<McpServerStore>().ListAsync(ctx.Org, ct);

        var candidates = new List<McpToolSearchCandidate>();
        var isOwnPrivate = McpRules.IsOwnPrivateTurn(ctx);
        foreach (var server in servers)
        {
            if (!server.Enabled) continue;
            if (server.AuthKind == McpAuthKind.OAuth && !isOwnPrivate) continue;
            foreach (var spec in server.EnabledTools())
            {
                if (wanted.Contains(spec.ToolName))
                    candidates.Add(new McpToolSearchCandidate(server, spec));
            }
        }

        if (candidates.Count == 0)
            return ToolResult.Ok("No enabled MCP tools are configured for this agent.", vis);

        var matches = McpToolSearch.Search(candidates, query, serverFilter, limit);
        return ToolResult.Ok(McpToolSearch.FormatResult(candidates, matches, query), vis);
    }
}
