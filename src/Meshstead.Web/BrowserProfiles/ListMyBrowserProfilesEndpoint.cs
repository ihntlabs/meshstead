using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Tools.BrowserProfiles;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.BrowserProfiles;

public static class ListMyBrowserProfilesEndpoint
{
    [NonTransactional]
    [WolverineGet("/api/me/browser-profiles")]
    public static async Task<IReadOnlyList<BrowserProfileView>> Get(
        [NotBody] Person caller,
        BrowserProfileStore profiles,
        IQuerySession session,
        CancellationToken ct)
    {
        var list = await profiles.ListForOwnerAsync(session, caller.OrgId, caller.Id, ct);
        if (list.Count == 0)
            return [];

        var agentIds = list
            .Select(p => p.AgentId)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Dictionary<string, string> agentNames = new(StringComparer.Ordinal);
        if (agentIds.Count > 0)
        {
            var agents = await session.LoadManyAsync<AgentDefinition>(ct, agentIds);
            foreach (var a in agents)
            {
                if (a.OrgId == caller.OrgId && !string.IsNullOrWhiteSpace(a.DisplayName))
                    agentNames[a.Id] = a.DisplayName;
            }
        }

        Dictionary<Guid, string> jobNames = [];
        if (list.Any(p => p.JobId is not null))
        {
            var jobs = await JobStore.MineAsync(session, caller.Id, caller.OrgId, ct);
            foreach (var j in jobs)
            {
                if (!string.IsNullOrWhiteSpace(j.Name))
                    jobNames[j.Id] = j.Name;
            }
        }

        return
        [
            .. list.Select(p => BrowserProfileViews.ToView(
                p,
                p.AgentId is not null && agentNames.TryGetValue(p.AgentId, out var an) ? an : null,
                p.JobId is { } jid && jobNames.TryGetValue(jid, out var jn) ? jn : null))
        ];
    }
}
