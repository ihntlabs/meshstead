using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Search;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// One registered tool, as the agent editor's picker shows it. <c>Note</c> is a line under the tool's name, or null for none.
/// <c>Automatic</c>: whether an agent may call it is not for an admin to tick (every agent may, or only a turn a job's check woke).
/// </summary>
public sealed record ToolListing(string Name, string Description, ToolEffect Effect, string? Note, string Group, bool Automatic);

public sealed record AdminToolsData(SearchSetting? Search, Organization? Org, IReadOnlyList<McpServer> McpServers);

public static class AdminToolsEndpoint
{
    /// <summary>The note under <c>web_search</c> while the org has chosen no search service.</summary>
    public const string SearchNotSetUp = "Not set up yet: an admin can choose a search service on the Providers page.";

    /// <summary>Loads the org's search setting, disabled plugins, and discovered MCP tools.</summary>
    public static async Task<AdminToolsData> LoadAsync([NotBody] Person caller, IQuerySession session, McpServerStore mcpServers, CancellationToken ct)
    {
        var search = await session.LoadAsync<SearchSetting>(caller.OrgId, ct);
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        var servers = await mcpServers.ListAsync(new OrgId(caller.OrgId), ct);
        return new AdminToolsData(search, org, servers);
    }

    /// <summary>
    /// Every enabled built-in and MCP tool in the org, so an admin can tick which ones an agent may call.
    /// Tools belonging to a disabled bundled plugin or a paused MCP server are omitted.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/tools")]
    public static IReadOnlyList<ToolListing> Get(IToolCatalog catalog, IPluginCatalog plugins, [NotBody] AdminToolsData data)
    {
        var list = catalog.All
            .Where(t => data.Org is null || data.Org.IsPluginEnabled(plugins.PluginOfTool(t.Name)))
            .Select(t => new ToolListing(t.Name, t.Description, t.Effect, t.Name == SearchSetting.ToolName && data.Search is null ? SearchNotSetUp : null,
                t.Group, catalog.AlwaysOffered.Contains(t.Name) || t.Name == Meshstead.Jobs.JobTools.Check))
            .ToList();

        foreach (var server in data.McpServers.Where(s => s.Enabled))
        {
            foreach (var spec in server.Tools)
            {
                var def = McpRules.ToToolDefinition(server, spec);
                list.Add(new ToolListing(def.Name, def.Description, def.Effect, null, def.Group, false));
            }
        }

        return list;
    }
}
