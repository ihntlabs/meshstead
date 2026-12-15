using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.ImageGen;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Providers.ChatGpt;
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

public sealed record AdminToolsData(SearchSetting? Search, ImageGenSetting? ImageGen, Organization? Org, IReadOnlyList<McpServer> McpServers, bool ChatGptLinked = false);

public static class AdminToolsEndpoint
{
    /// <summary>The note under <c>web_search</c> while the org has chosen no search service.</summary>
    public const string SearchNotSetUp = "Not set up yet: an admin can choose a search service on the Providers page.";

    /// <summary>The note under <c>generate_image</c> while the org has chosen no image generation service.</summary>
    public const string ImageGenNotSetUp = "Not set up yet: an admin can set up image generation on the Providers page.";

    /// <summary>Loads the org's search/image-gen settings, disabled plugins, and discovered MCP tools.</summary>
    public static async Task<AdminToolsData> LoadAsync([NotBody] Person caller, IQuerySession session, McpServerStore mcpServers, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var searchRead = batch.Load<SearchSetting>(caller.OrgId);
        var imageGenRead = batch.Load<ImageGenSetting>(caller.OrgId);
        var orgRead = batch.Load<Organization>(caller.OrgId);
        var chatGptRead = batch.Query<ChatGptAccountTokens>().Where(t => t.OrgId == caller.OrgId && !t.NeedsSignIn).Any();
        await batch.Execute(ct);

        var search = await searchRead;
        var imageGen = await imageGenRead;
        var org = await orgRead;
        var chatGptLinked = await chatGptRead;
        var servers = await mcpServers.ListAsync(new OrgId(caller.OrgId), ct);
        return new AdminToolsData(search, imageGen, org, servers, chatGptLinked);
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
            .Select(t => new ToolListing(
                t.Name,
                t.Description,
                t.Effect,
                t.Name == SearchSetting.ToolName && data.Search is null ? SearchNotSetUp
                    : t.Name == ImageGenSetting.ToolName && !(data.ImageGen is { Disabled: false } || (data.ImageGen is null && data.ChatGptLinked)) ? ImageGenNotSetUp
                    : t.Name is Meshstead.Knowledge.KnowledgeTools.Search or Meshstead.Knowledge.KnowledgeTools.List or Meshstead.Knowledge.KnowledgeTools.Read
                        ? "Automatically enabled whenever knowledge collections are attached to this agent. Tick manually only to allow searching any readable collection without attaching specific ones."
                    : null,
                t.Group,
                catalog.AlwaysOffered.Contains(t.Name) || t.Name == Meshstead.Jobs.JobTools.Check))
            .ToList();

        foreach (var server in data.McpServers.Where(s => s.Enabled))
        {
            foreach (var spec in server.EnabledModelTools())
            {
                var def = McpRules.ToToolDefinition(server, spec);
                list.Add(new ToolListing(def.Name, def.Description, def.Effect, null, def.Group, false));
            }
        }

        return list;
    }
}
