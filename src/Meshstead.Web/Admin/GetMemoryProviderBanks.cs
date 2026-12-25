using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record ComputedExternalBankView(
    string TargetKind,
    Guid TargetId,
    string TargetName,
    string? AgentId,
    string? AgentName,
    string BankId);

public sealed record ExternalMemoryBanksView(
    bool IsolatePrivateByAgent,
    IReadOnlyList<ComputedExternalBankView> ComputedBanks,
    IReadOnlyList<ExternalMemoryBankMappingView> Mappings);

public sealed record MemoryProviderBanksLoaded(
    ExternalMemoryConfig? Config,
    IReadOnlyList<Person> People,
    IReadOnlyList<Room> Rooms,
    IReadOnlyList<AgentDefinition> Agents);

public static class GetMemoryProviderBanksEndpoint
{
    public static async Task<MemoryProviderBanksLoaded> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configRead = batch.Load<ExternalMemoryConfig>(caller.OrgId);
        var peopleRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null)
            .OrderBy(p => p.DisplayName)
            .ToList();
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.DeletingAt == null && r.ArchivedAt == null)
            .OrderBy(r => r.Name)
            .ToList();
        var agentsRead = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null && a.OwnerPersonId == null)
            .OrderBy(a => a.DisplayName)
            .ToList();
        await batch.Execute(ct);

        return new MemoryProviderBanksLoaded(
            await configRead,
            await peopleRead,
            await roomsRead,
            await agentsRead);
    }

    [Authorize(Policy = Policies.Admin)]
    [NonTransactional]
    [WolverineGet("/api/admin/memory-provider/banks")]
    public static ExternalMemoryBanksView Get(
        [NotBody] MemoryProviderBanksLoaded loaded,
        [NotBody] Person caller)
    {
        var config = loaded.Config;
        var isolate = config?.IsolatePrivateByAgent ?? false;
        var prefix = config?.BankPrefix;
        var computed = new List<ComputedExternalBankView>();

        foreach (var person in loaded.People)
        {
            if (isolate)
            {
                foreach (var agent in loaded.Agents)
                {
                    computed.Add(new ComputedExternalBankView(
                        "private",
                        person.Id,
                        person.DisplayName,
                        agent.Id,
                        agent.DisplayName,
                        ExternalMemoryScopeKey.ForPrivateAgent(caller.OrgId, person.Id, agent.Id, prefix)));
                }
            }
            else
            {
                computed.Add(new ComputedExternalBankView(
                    "private",
                    person.Id,
                    person.DisplayName,
                    null,
                    null,
                    ExternalMemoryScopeKey.ForPrivate(caller.OrgId, person.Id, prefix)));
            }
        }

        foreach (var room in loaded.Rooms)
        {
            computed.Add(new ComputedExternalBankView(
                "room",
                room.Id,
                room.Name,
                null,
                null,
                ExternalMemoryScopeKey.ForRoom(caller.OrgId, room.Id, prefix)));
        }

        foreach (var agent in loaded.Agents.Where(a => a.MemoryScope == AgentMemoryScope.Shared))
        {
            computed.Add(new ComputedExternalBankView(
                "agent",
                caller.OrgId,
                agent.DisplayName,
                agent.Id,
                agent.DisplayName,
                ExternalMemoryScopeKey.ForAgent(caller.OrgId, agent.Id, prefix)));
        }

        var mappings = config?.BankMappings.Select(GetMemoryProviderEndpoint.ToView).ToList() ?? [];
        return new ExternalMemoryBanksView(isolate, computed, mappings);
    }
}
