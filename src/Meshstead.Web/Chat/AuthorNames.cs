using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>
/// The display names of one org's people and agents, read once for a page of rows. Public so that a loader can hand it to its endpoint
/// method as a loaded value (the skill pages' <c>LoadAsync</c>s do).
/// </summary>
public sealed class AuthorNames(Dictionary<Guid, string> people, Dictionary<string, string> agents)
{
    public static async Task<AuthorNames> LoadAsync(IQuerySession session, Guid orgId, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var peopleRead = batch.Query<Person>().Where(p => p.OrgId == orgId).ToList();
        var agentsRead = batch.Query<AgentDefinition>().Where(a => a.OrgId == orgId).ToList();
        await batch.Execute(ct);
        var people = await peopleRead;
        var agents = await agentsRead;
        return new AuthorNames(people.ToDictionary(p => p.Id, p => p.DisplayName), agents.ToDictionary(a => a.Id, a => a.DisplayName));
    }

    public string Person(Guid id) => people.TryGetValue(id, out var n) ? n : "Someone";
    public string Agent(string id) => agents.TryGetValue(id, out var n) ? n : id;

    public string For(MessageRecord r) => r.AuthorKind switch
    {
        AuthorKind.Person when Guid.TryParse(r.AuthorId, out var id) && people.TryGetValue(id, out var n) => n,
        AuthorKind.Agent when agents.TryGetValue(r.AuthorId, out var n) => n,
        // From the name the job's message was posted with, so an old post keeps its name after the job is gone.
        AuthorKind.Job => JobPosts.Label(r.Job),
        AuthorKind.Process => ProcessPosts.Label(r.Process),
        AuthorKind.Subagent => SubagentPosts.Label(r.Subagent),
        _ => "Someone",
    };
}
