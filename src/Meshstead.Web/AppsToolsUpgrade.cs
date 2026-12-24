using Marten;
using Marten.Schema;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Tools.Apps;
using Meshstead.Web.Admin;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web;

/// <summary>
/// One-time startup backfill adding <c>app_*</c> tools to existing native agents that already have
/// <c>render_card</c> or <c>write_file</c>, gated per <see cref="Organization"/> by
/// <see cref="Organization.AppsToolsVersion"/> so later admin tool changes are never overwritten.
/// </summary>
public static class AppsToolsUpgrade
{
    public const int CurrentVersion = 1;

    private static readonly string[] AppTools =
    [
        AppToolNames.Publish,
        AppToolNames.List,
        AppToolNames.ReadState,
        AppToolNames.WriteState,
    ];

    public static async Task<int> RunAsync(IDocumentStore store, CancellationToken ct, ILogger? log = null)
    {
        await using var session = store.LightweightSession();
        var orgs = (await session.Query<Organization>().ToListAsync(ct))
            .Where(o => o.AppsToolsVersion < CurrentVersion)
            .ToList();
        if (orgs.Count == 0) return 0;

        var updatedAgents = 0;
        foreach (var org in orgs)
        {
            var agents = await session.Query<AgentDefinition>()
                .Where(a => a.OrgId == org.Id)
                .ToListAsync(ct);

            foreach (var agent in agents)
            {
                if (agent.Runtime != AgentRuntimeKind.Native) continue;
                if (!agent.Tools.Contains(Meshstead.Tools.RenderCardTool.Name, StringComparer.OrdinalIgnoreCase)
                    && !agent.Tools.Contains("write_file", StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var merged = new HashSet<string>(agent.Tools, StringComparer.OrdinalIgnoreCase);
                var added = false;
                foreach (var tool in AppTools)
                    added |= merged.Add(tool);

                if (added)
                {
                    agent.Tools = AgentRules.StoredTools(merged);
                    session.Store(agent);
                    updatedAgents++;
                }
            }

            org.AppsToolsVersion = CurrentVersion;
            session.Store(org);
            log?.LogInformation("Backfilled Meshstead App tools for org {OrgId} ({UpdatedAgents} agent(s) updated).", org.Id, updatedAgents);
        }

        await session.SaveChangesAsync(ct);
        return updatedAgents;
    }
}

/// <summary>Runs <see cref="AppsToolsUpgrade"/> during Marten initial data population.</summary>
public sealed class AppsToolsUpgradeInitialData(ILogger<AppsToolsUpgradeInitialData> log) : IInitialData
{
    public async Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        await AppsToolsUpgrade.RunAsync(store, cancellation, log);
}
