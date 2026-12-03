using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PluginListing(
    string Id,
    string Name,
    string Description,
    bool Enabled,
    IReadOnlyList<string> ToolNames,
    IReadOnlyList<string> ConnectionKindIds);

public sealed record PluginEnabledInput(bool? Enabled);

public static class AdminListPluginsEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/plugins")]
    public static IReadOnlyList<PluginListing> Get(IPluginCatalog plugins, [NotBody] Organization? org) =>
        plugins.All
            .Select(p => new PluginListing(
                p.Id,
                p.Name,
                p.Description,
                org?.IsPluginEnabled(p.Id) ?? true,
                p.ToolNames,
                p.ConnectionKindIds))
            .ToList();
}

public static class AdminPutPluginEndpoint
{
    public sealed record Plan(Organization Org, PluginInfo Info);

    public static async Task<(ProblemDetails, Plan?)> LoadAsync(
        string id,
        PluginEnabledInput input,
        [NotBody] Person caller,
        IQuerySession session,
        IPluginCatalog plugins,
        CancellationToken ct)
    {
        if (!plugins.TryGet(id, out var info) || info is null)
            return (Refusals.NotFound(), null);
        if (input?.Enabled is null)
            return (Refusals.BadRequest("Say whether the plugin is enabled."), null);
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is null)
            return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, new Plan(org, info));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/plugins/{id}")]
    public static (PluginListing, Store<Organization>) Put(
        PluginEnabledInput input,
        [NotBody] Plan plan)
    {
        var enabled = input.Enabled!.Value;
        plan.Org.DisabledPlugins ??= [];
        plan.Org.DisabledPlugins.RemoveAll(x => string.Equals(x, plan.Info.Id, StringComparison.OrdinalIgnoreCase));
        if (!enabled)
            plan.Org.DisabledPlugins.Add(plan.Info.Id);

        var view = new PluginListing(
            plan.Info.Id,
            plan.Info.Name,
            plan.Info.Description,
            enabled,
            plan.Info.ToolNames,
            plan.Info.ConnectionKindIds);
        return (view, Storage.Store(plan.Org));
    }
}
