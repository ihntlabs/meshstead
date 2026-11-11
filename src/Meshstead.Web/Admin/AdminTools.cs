using Microsoft.AspNetCore.Authorization;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>One registered tool, as the agent editor's picker shows it.</summary>
public sealed record ToolListing(string Name, string Description, ToolEffect Effect);

public static class AdminToolsEndpoint
{
    /// <summary>Every tool the app has registered, by name, so an admin can tick which ones an agent may call.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/tools")]
    public static IReadOnlyList<ToolListing> Get(IToolCatalog catalog) =>
        catalog.All.Select(t => new ToolListing(t.Name, t.Description, t.Effect)).ToList();
}
