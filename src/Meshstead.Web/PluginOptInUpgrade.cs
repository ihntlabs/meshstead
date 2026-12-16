using Marten;
using Marten.Schema;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.Jobs;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web;

/// <summary>
/// Migrates pre-opt-in <see cref="Organization"/> documents (<c>PluginsOptInVersion &lt; 1</c>) to explicit
/// <see cref="Organization.EnabledPlugins"/> without disabling integrations that were already in active use.
/// Strictly idempotent: once migrated, re-running changes nothing.
/// </summary>
public static class PluginOptInUpgrade
{
    public const int CurrentVersion = 1;

    public static async Task<int> RunAsync(IDocumentStore store, IEnumerable<IMeshsteadPlugin> plugins, CancellationToken ct, ILogger? log = null)
    {
        await using var session = store.LightweightSession();
        // Load orgs in memory so legacy JSONB docs without a PluginsOptInVersion key (SQL NULL < 1 -> false) are still migrated.
        var orgs = (await session.Query<Organization>().ToListAsync(ct))
            .Where(o => o.PluginsOptInVersion < CurrentVersion)
            .ToList();
        if (orgs.Count == 0) return 0;

        var changed = 0;
        foreach (var org in orgs)
        {
            var legacyDisabled = new HashSet<string>(org.DisabledPlugins ?? [], StringComparer.OrdinalIgnoreCase);
            var enabled = new HashSet<string>(org.EnabledPlugins ?? [], StringComparer.OrdinalIgnoreCase);

            foreach (var plugin in plugins)
            {
                if (plugin.DefaultEnabled && !legacyDisabled.Contains(plugin.Id))
                    enabled.Add(plugin.Id);
            }

            var batch = session.CreateBatchQuery();
            var orgAgentsTask = batch.Query<AgentDefinition>().Where(a => a.OrgId == org.Id).ToList();
            var bridgesTask = UserDeviceStore.ListActiveLanBridgesForOrg(batch, org.Id);
            var oauthTask = batch.Load<OAuthClientsConfig>(org.Id);
            await batch.Execute(ct);

            var orgAgents = await orgAgentsTask;
            var bridges = await bridgesTask;
            var orgOAuth = await oauthTask;
            var orgJobs = await JobStore.InOrgAsync(session, org.Id, ct);

            if (!legacyDisabled.Contains("home_assistant")
                && (await ConnectionStore.AnyKindInOrgAsync(session, org.Id, "home_assistant", ct)
                    || orgAgents.Any(a => a.Tools.Any(t => t.StartsWith("ha_", StringComparison.Ordinal)))
                    || bridges.Count > 0))
            {
                enabled.Add("home_assistant");
            }

            if (!legacyDisabled.Contains("github")
                && (await ConnectionStore.AnyKindInOrgAsync(session, org.Id, "github", ct)
                    || orgOAuth?.EntryOf("github") is not null))
            {
                enabled.Add("github");
            }

            if (!legacyDisabled.Contains(MailCalendarPlugin.PluginId)
                && (await MailCalAccountStore.AnyInOrgAsync(session, org.Id, ct)
                    || orgAgents.Any(a => a.Tools.Any(t =>
                        t.StartsWith("mail_", StringComparison.Ordinal)
                        || t.StartsWith("calendar_", StringComparison.Ordinal)
                        || string.Equals(t, MailCalConfigTools.RequestConfig, StringComparison.Ordinal)))
                    || orgJobs.Any(j => j.Arrival is { Source: JobArrivalSource.Mail or JobArrivalSource.Calendar or JobArrivalSource.MailAndCalendar })
                    || orgOAuth?.EntryOf("google") is not null))
            {
                enabled.Add(MailCalendarPlugin.PluginId);
            }

            org.EnabledPlugins = [.. enabled.Order(StringComparer.OrdinalIgnoreCase)];
            org.DisabledPlugins = null;
            org.PluginsOptInVersion = CurrentVersion;
            session.Store(org);
            changed++;
            log?.LogInformation("Migrated org {OrgId} to opt-in plugins ({Count} enabled).", org.Id, org.EnabledPlugins.Count);
        }

        await session.SaveChangesAsync(ct);
        return changed;
    }
}

/// <summary>Runs <see cref="PluginOptInUpgrade"/> during Marten initial data population.</summary>
public sealed class PluginOptInUpgradeInitialData(IEnumerable<IMeshsteadPlugin> plugins, ILogger<PluginOptInUpgradeInitialData> log) : IInitialData
{
    public async Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        await PluginOptInUpgrade.RunAsync(store, plugins, cancellation, log);
}
