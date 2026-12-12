using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

/// <summary>Learned facts grouped by the person they are about, for the caller's People Cards view.</summary>
public sealed record PersonCardView(
    Guid PersonId,
    string DisplayName,
    bool IsSelf,
    IReadOnlyList<LearnedMemoryView> Facts);

public static class ListMyPeopleCardsEndpoint
{
    public static async Task<IReadOnlyList<PersonCardView>> LoadAsync(
        [NotBody] Person caller,
        LearnedStore learned,
        IQuerySession session,
        CancellationToken ct,
        string? agent = null)
    {
        var items = await learned.ListForAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        var agentFilter = string.IsNullOrWhiteSpace(agent) ? null : agent.Trim();

        var aboutItems = items
            .Where(m => m.About is not null
                && (agentFilter is null || string.Equals(m.Agent, agentFilter, StringComparison.Ordinal)))
            .ToList();

        if (aboutItems.Count == 0)
            return [];

        var personIds = aboutItems.Select(m => m.About!.Value).Distinct().ToArray();
        var people = (await session.LoadManyAsync<Person>(ct, personIds))
            .Where(p => p.OrgId == caller.OrgId)
            .ToDictionary(p => p.Id);

        if (people.Count == 0)
            return [];

        var validItems = aboutItems.Where(m => people.ContainsKey(m.About!.Value)).ToList();
        if (validItems.Count == 0)
            return [];

        var aboutByMemoryId = validItems.ToDictionary(m => m.Id, m => m.About!.Value);
        var views = await ListMyLearnedEndpoint.ViewsAsync(validItems, session, ct);
        if (views.Count == 0)
            return [];

        var factsByPerson = new Dictionary<Guid, List<LearnedMemoryView>>();
        foreach (var view in views)
        {
            if (!aboutByMemoryId.TryGetValue(view.Id, out var personId))
                continue;

            if (!factsByPerson.TryGetValue(personId, out var list))
            {
                list = [];
                factsByPerson[personId] = list;
            }
            list.Add(view);
        }

        return [.. factsByPerson
            .Select(kvp =>
            {
                var person = people[kvp.Key];
                return new PersonCardView(
                    person.Id,
                    person.DisplayName,
                    person.Id == caller.Id,
                    kvp.Value);
            })
            .OrderByDescending(c => c.IsSelf)
            .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Visible learned facts grouped into People Cards (caller's own card first, then alphabetical).</summary>
    [NonTransactional]
    [WolverineGet("/api/me/people-cards")]
    public static IReadOnlyList<PersonCardView> Get([NotBody] IReadOnlyList<PersonCardView> cards) => cards;
}
