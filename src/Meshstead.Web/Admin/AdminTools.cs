using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Search;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// One registered tool, as the agent editor's picker shows it. <c>Note</c> is a line under the tool's name, or null for none.
/// <c>Automatic</c>: whether an agent may call it is not for an admin to tick (every agent may, or only a turn a job's check woke).
/// </summary>
public sealed record ToolListing(string Name, string Description, ToolEffect Effect, string? Note, string Group, bool Automatic);

public static class AdminToolsEndpoint
{
    /// <summary>The note under <c>web_search</c> while the org has chosen no search service.</summary>
    public const string SearchNotSetUp = "Not set up yet: an admin can choose a search service on the Providers page.";

    /// <summary>The caller's org's search setting, or null when search is off (the caller is the caller middleware's, <c>[NotBody] Person caller</c>).</summary>
    public static Task<SearchSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<SearchSetting>(caller.OrgId, ct);

    /// <summary>
    /// Every tool the app has registered, by name, so an admin can tick which ones an agent may call. The tool stays tickable while search
    /// is off; its note says how to turn search on.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/tools")]
    public static IReadOnlyList<ToolListing> Get(IToolCatalog catalog, [NotBody] SearchSetting? search) =>
        catalog.All
            .Select(t => new ToolListing(t.Name, t.Description, t.Effect, t.Name == SearchSetting.ToolName && search is null ? SearchNotSetUp : null,
                t.Group, catalog.AlwaysOffered.Contains(t.Name) || t.Name == Meshstead.Jobs.JobTools.Check))
            .ToList();
}
