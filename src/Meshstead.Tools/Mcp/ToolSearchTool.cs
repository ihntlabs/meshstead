using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// <c>tool_search</c>: searches and unlocks deferred specialty built-in tools and MCP tools enabled on the calling
/// agent so large tool catalogs do not bloat the system/tool-schema prompt until needed.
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
              "description": "Keywords, tool name, or capability to search for (leave empty or '*' to browse available deferred tools)."
            },
            "group": {
              "type": "string",
              "description": "Optional built-in tool group (e.g. Admin, Boards, Lists, Vault, Jobs, Knowledge, Home Assistant) or MCP server slug to narrow results."
            },
            "server": {
              "type": "string",
              "description": "Optional MCP server slug or name (or built-in group) to narrow results."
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
        "Search and unlock DEFERRED specialty built-in and MCP tools enabled for this agent by keyword, group, or server name. Only deferred tools appear here; active core/workspace/memory/skills/web/mail/device_* tools are already declared directly in your tool list. Returns full schemas and makes matched tools callable on the next step.",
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
        if (!McpManagementHelpers.TryGetOptionalString(root, "group", out var groupFilter, out var gErr))
            return ToolResult.Fail(gErr!, vis);
        if (!McpManagementHelpers.TryGetOptionalString(root, "server", out var serverFilter, out var sErr))
            return ToolResult.Fail(sErr!, vis);
        if (!McpManagementHelpers.TryGetOptionalInt(root, "limit", McpToolSearch.DefaultLimit, 1, McpToolSearch.MaxLimit, out var limit, out var lErr))
            return ToolResult.Fail(lErr!, vis);

        var db = services.GetRequiredService<IDocumentStore>();
        AgentDefinition? agent;
        Organization? orgDoc;
        await using (var q = db.QuerySession())
        {
            var batch = q.CreateBatchQuery();
            var agentTask = batch.Load<AgentDefinition>(ctx.Agent.Value);
            var orgTask = batch.Load<Organization>(ctx.Org.Value);
            await batch.Execute(ct);
            agent = await agentTask;
            orgDoc = await orgTask;
        }

        if (agent is null || agent.OrgId != ctx.Org.Value)
            return ToolResult.Fail($"Agent \"{ctx.Agent.Value}\" was not found in this org.", vis);

        var wanted = agent.Tools.ToHashSet(StringComparer.Ordinal);
        var candidates = new List<UnifiedToolSearchCandidate>();

        // 1. Enabled foldable specialty built-in/plugin tools on this agent (never core/dormant tools like device_*, web_search, etc.).
        var catalog = services.GetService<IToolCatalog>();
        if (catalog is not null)
        {
            var plugins = services.GetService<IPluginCatalog>();
            candidates.AddRange(CollectBuiltInCandidates(agent, ctx, catalog, plugins, orgDoc));
        }

        // 2. Enabled MCP tools on this agent.
        var servers = await services.GetRequiredService<McpServerStore>().ListAsync(ctx.Org, ct);
        var isOwnPrivate = McpRules.IsOwnPrivateTurn(ctx);
        foreach (var server in servers)
        {
            if (!server.Enabled) continue;
            if (server.AuthKind == McpAuthKind.OAuth && !isOwnPrivate) continue;
            foreach (var spec in server.EnabledTools())
            {
                if (wanted.Contains(spec.ToolName))
                    candidates.Add(UnifiedToolSearchCandidate.FromMcp(server, spec));
            }
        }

        if (candidates.Count == 0)
            return ToolResult.Ok("No enabled tools are configured for this agent.", vis);

        var effectiveFilter = !string.IsNullOrWhiteSpace(groupFilter) ? groupFilter : serverFilter;
        var matches = McpToolSearch.SearchUnified(candidates, query, effectiveFilter, limit);
        return ToolResult.Ok(McpToolSearch.FormatUnifiedResult(candidates, matches, query), vis);
    }

    /// <summary>
    /// Collects only the foldable specialty built-in/plugin tools eligible for <c>tool_search</c> on this turn,
    /// sharing <see cref="McpToolSearch.IsFoldableBuiltIn"/> with <c>UnifiedToolFolding</c> so core/dormant tools
    /// (such as Wall-1 <c>device_*</c>, unconfigured <c>web_search</c>/<c>generate_image</c>/<c>mail_*</c>, and eager workspace tools)
    /// are never exposed or leaked through <c>tool_search</c>.
    /// </summary>
    public static IReadOnlyList<UnifiedToolSearchCandidate> CollectBuiltInCandidates(
        AgentDefinition agent,
        TurnContext ctx,
        IToolCatalog catalog,
        IPluginCatalog? plugins = null,
        Organization? orgDoc = null)
    {
        bool ToolAllowed(string toolName) =>
            plugins is null || orgDoc is null || orgDoc.IsPluginEnabled(plugins.PluginOfTool(toolName));

        var pinBoards = Initiators.BoardCardOf(ctx.InitiatedBy) is not null;
        var pinKnowledge = agent.KnowledgeCollectionIds.Count > 0;
        var offeredBuiltIns = JobTools.OfferedTo(catalog.For(agent.Tools), ctx.InitiatedBy, gated: false);
        var results = new List<UnifiedToolSearchCandidate>();
        foreach (var def in offeredBuiltIns)
        {
            if (!McpToolSearch.IsFoldableBuiltIn(def, pinBoards: pinBoards, pinKnowledge: pinKnowledge, pinJobCheck: false))
                continue;
            if (!ToolAllowed(def.Name)) continue;
            results.Add(UnifiedToolSearchCandidate.FromBuiltIn(def));
        }
        return results;
    }
}
