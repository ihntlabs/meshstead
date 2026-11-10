using Marten;
using Porchlight.Agents;
using Porchlight.Circles;
using Porchlight.Rooms;

namespace Porchlight.Web.Chat;

internal sealed class AuthorNames(Dictionary<Guid, string> people, Dictionary<string, string> agents)
{
    public static async Task<AuthorNames> LoadAsync(IQuerySession session, Guid circleId, CancellationToken ct)
    {
        var people = await session.Query<Person>().Where(p => p.CircleId == circleId).ToListAsync(ct);
        var agents = await session.Query<AgentDefinition>().Where(a => a.CircleId == circleId).ToListAsync(ct);
        return new AuthorNames(people.ToDictionary(p => p.Id, p => p.DisplayName), agents.ToDictionary(a => a.Id, a => a.DisplayName));
    }

    public string Person(Guid id) => people.TryGetValue(id, out var n) ? n : "Someone";
    public string Agent(string id) => agents.TryGetValue(id, out var n) ? n : id;

    public string For(MessageRecord r) => r.AuthorKind switch
    {
        AuthorKind.Person when Guid.TryParse(r.AuthorId, out var id) && people.TryGetValue(id, out var n) => n,
        AuthorKind.Agent when agents.TryGetValue(r.AuthorId, out var n) => n,
        _ => "Someone",
    };
}
