using Marten;
using Marten.Schema;
using Meshstead.Agents;
using Meshstead.Rooms;

namespace Meshstead.Web.Admin;

/// <summary>
/// Idempotent startup backfill for <see cref="ProviderCallRecord.OrgId"/>, <see cref="ProviderCallRecord.PersonId"/>,
/// and migration of legacy non-event-sourced records (<c>"memory learning"</c>, <c>"skill review"</c>) into
/// <see cref="BackgroundProviderCallRecord"/>.
/// </summary>
public sealed class ProviderCallRecordInitialData : IInitialData
{
    public async Task Populate(IDocumentStore store, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var missingOrg = await session.Query<ProviderCallRecord>()
            .Where(c => c.OrgId == Guid.Empty)
            .ToListAsync(ct);
        var legacyBg = await session.Query<ProviderCallRecord>()
            .Where(c => c.Purpose == "memory learning" || c.Purpose == "skill review")
            .ToListAsync(ct);
        var missingPerson = await session.Query<ProviderCallRecord>()
            .Where(c => !c.PersonResolved)
            .ToListAsync(ct);

        if (missingOrg.Count == 0 && legacyBg.Count == 0 && missingPerson.Count == 0)
            return;

        var threadIds = missingOrg.Concat(legacyBg).Select(c => c.ThreadId).Where(id => id != Guid.Empty).Distinct().ToArray();
        var agentIds = missingOrg.Concat(legacyBg).Select(c => c.Agent).Where(a => !string.IsNullOrEmpty(a)).Distinct().ToArray();
        var threads = threadIds.Length > 0
            ? (await session.LoadManyAsync<ConversationThread>(ct, threadIds)).ToDictionary(t => t.Id, t => t.OrgId)
            : new Dictionary<Guid, Guid>();
        var agents = agentIds.Length > 0
            ? (await session.LoadManyAsync<AgentDefinition>(ct, agentIds)).ToDictionary(a => a.Id, a => a.OrgId)
            : new Dictionary<string, Guid>(StringComparer.Ordinal);

        Guid ResolveOrgId(ProviderCallRecord record)
        {
            if (record.OrgId != Guid.Empty) return record.OrgId;
            if (threads.TryGetValue(record.ThreadId, out var tOrg) && tOrg != Guid.Empty) return tOrg;
            if (agents.TryGetValue(record.Agent, out var aOrg) && aOrg != Guid.Empty) return aOrg;
            return Guid.Empty;
        }

        var legacyIds = new HashSet<Guid>(legacyBg.Select(c => c.Id));
        foreach (var record in legacyBg)
        {
            session.Store(new BackgroundProviderCallRecord
            {
                Id = record.Id,
                OrgId = ResolveOrgId(record),
                ThreadId = record.ThreadId,
                Agent = record.Agent,
                Purpose = record.Purpose,
                Provider = record.Provider,
                Model = record.Model,
                InputTokens = record.InputTokens,
                OutputTokens = record.OutputTokens,
                CachedInputTokens = record.CachedInputTokens,
                At = record.At,
            });
            session.Delete<ProviderCallRecord>(record.Id);
        }

        var toStore = new Dictionary<Guid, ProviderCallRecord>();
        foreach (var record in missingOrg)
        {
            if (legacyIds.Contains(record.Id)) continue;
            var orgId = ResolveOrgId(record);
            if (orgId != Guid.Empty)
            {
                record.OrgId = orgId;
                toStore[record.Id] = record;
            }
        }

        var turnIds = missingPerson
            .Where(c => !legacyIds.Contains(c.Id) && c.TurnId != Guid.Empty)
            .Select(c => c.TurnId)
            .Distinct()
            .ToArray();
        var turns = turnIds.Length > 0
            ? (await session.LoadManyAsync<TurnRecord>(ct, turnIds)).ToDictionary(t => t.Id, t => t.Speaker)
            : new Dictionary<Guid, Guid>();

        foreach (var record in missingPerson)
        {
            if (legacyIds.Contains(record.Id)) continue;
            var target = toStore.TryGetValue(record.Id, out var existing) ? existing : record;
            target.PersonId = target.TurnId != Guid.Empty && turns.TryGetValue(target.TurnId, out var speaker) && speaker != Guid.Empty
                ? speaker
                : null;
            target.PersonResolved = true;
            toStore[target.Id] = target;
        }

        foreach (var record in toStore.Values)
            session.Store(record);

        await session.SaveChangesAsync(ct);
    }
}
