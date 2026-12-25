using Marten;
using Marten.Schema;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Tools.Apps;
using Meshstead.Web.Admin;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web;

/// <summary>
/// Idempotent startup backfill adding <c>app_*</c> tools to existing native agents, gated per
/// <see cref="Organization"/> by <see cref="Organization.AppsToolsVersion"/> so later admin tool
/// changes are never overwritten:
/// <list type="bullet">
/// <item>v0 → v2: backfills all 7 <c>app_*</c> tools onto Native agents with <c>render_card</c> or <c>write_file</c>.</item>
/// <item>v1 → v2: backfills <c>app_sql_query</c>, <c>app_sql_exec</c>, and <c>app_get_bundle</c> onto Native agents that currently have
/// <c>app_publish</c> or <c>app_read_state</c> (preserving any deliberate admin removals since v1).</item>
/// </list>
/// </summary>
public static class AppsToolsUpgrade
{
    public const int CurrentVersion = 2;

    private static readonly string[] AllAppTools =
    [
        AppToolNames.Publish,
        AppToolNames.List,
        AppToolNames.ReadState,
        AppToolNames.WriteState,
        AppToolNames.SqlQuery,
        AppToolNames.SqlExec,
        AppToolNames.GetBundle,
    ];

    private static readonly string[] Tier2AppTools =
    [
        AppToolNames.SqlQuery,
        AppToolNames.SqlExec,
        AppToolNames.GetBundle,
    ];

    public static async Task<int> RunAsync(IDocumentStore store, CancellationToken ct, ILogger? log = null)
    {
        await using var session = store.LightweightSession();
        var orgs = (await session.Query<Organization>().ToListAsync(ct))
            .Where(o => o.AppsToolsVersion < CurrentVersion)
            .ToList();
        if (orgs.Count == 0) return 0;

        var totalUpdated = 0;
        foreach (var org in orgs)
        {
            var orgUpdated = 0;
            var agents = await session.Query<AgentDefinition>()
                .Where(a => a.OrgId == org.Id)
                .ToListAsync(ct);

            var toolsToAdd = org.AppsToolsVersion == 0 ? AllAppTools : Tier2AppTools;

            foreach (var agent in agents)
            {
                if (agent.Runtime != AgentRuntimeKind.Native) continue;

                var eligible = org.AppsToolsVersion == 0
                    ? agent.Tools.Contains(Meshstead.Tools.RenderCardTool.Name, StringComparer.OrdinalIgnoreCase)
                        || agent.Tools.Contains("write_file", StringComparer.OrdinalIgnoreCase)
                    : agent.Tools.Contains(AppToolNames.Publish, StringComparer.OrdinalIgnoreCase)
                        || agent.Tools.Contains(AppToolNames.ReadState, StringComparer.OrdinalIgnoreCase);

                if (!eligible) continue;

                var merged = new HashSet<string>(agent.Tools, StringComparer.OrdinalIgnoreCase);
                var added = false;
                foreach (var tool in toolsToAdd)
                    added |= merged.Add(tool);

                if (added)
                {
                    agent.Tools = Meshstead.Web.Admin.AgentRules.StoredTools(merged);
                    session.Store(agent);
                    orgUpdated++;
                }
            }

            totalUpdated += orgUpdated;
            var fromVersion = org.AppsToolsVersion;
            org.AppsToolsVersion = CurrentVersion;
            session.Store(org);
            log?.LogInformation(
                "Backfilled Meshstead App tools v{From}→v{To} for org {OrgId} ({UpdatedAgents} agent(s) updated).",
                fromVersion,
                CurrentVersion,
                org.Id,
                orgUpdated);
        }

        await session.SaveChangesAsync(ct);
        return totalUpdated;
    }
}

/// <summary>Runs <see cref="AppsToolsUpgrade"/> during Marten initial data population.</summary>
public sealed class AppsToolsUpgradeInitialData(ILogger<AppsToolsUpgradeInitialData> log) : IInitialData
{
    public async Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        await AppsToolsUpgrade.RunAsync(store, cancellation, log);
}
