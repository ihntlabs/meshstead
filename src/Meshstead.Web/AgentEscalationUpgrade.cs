using Marten;
using Marten.Schema;
using Meshstead.Agents;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web;

/// <summary>
/// Backfills <see cref="AgentDefinition.EscalationModel"/> from the first outage fallback for agents that already had
/// verification-gated model routing enabled before escalation models were decoupled from <see cref="AgentDefinition.Fallbacks"/>.
/// Strictly idempotent: leaves <see cref="AgentDefinition.Fallbacks"/> intact and never touches an agent that already has an
/// <see cref="AgentDefinition.EscalationModel"/>.
/// </summary>
public sealed class AgentEscalationUpgrade(ILogger<AgentEscalationUpgrade> log) : IInitialData
{
    public async Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        await RunAsync(store, cancellation, log);

    public static async Task<int> RunAsync(IDocumentStore store, CancellationToken ct, ILogger? log = null)
    {
        await using var session = store.LightweightSession();
        // Filter in memory so legacy JSONB docs missing EscalationModel or ModelRouting keys are never missed by SQL NULL semantics.
        var candidates = (await session.Query<AgentDefinition>().ToListAsync(ct))
            .Where(a => a.EscalationModel is null
                && a.ModelRouting is { Enabled: true }
                && a.Fallbacks.Count > 0)
            .ToList();
        if (candidates.Count == 0) return 0;

        foreach (var agent in candidates)
        {
            var first = agent.Fallbacks[0];
            agent.EscalationModel = new ProviderChoice(first.Provider, first.Model);
            session.Store(agent);
            log?.LogInformation(
                "Backfilled EscalationModel for agent {AgentId} to {Provider}/{Model} from first fallback.",
                agent.Id, agent.EscalationModel.Provider, agent.EscalationModel.Model);
        }

        await session.SaveChangesAsync(ct);
        return candidates.Count;
    }
}
