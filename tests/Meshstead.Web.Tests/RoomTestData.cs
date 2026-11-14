using System.Text.Json;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests;

public sealed record RoomRef(Guid RoomId);
public sealed record ThreadRef(Guid ThreadId);

/// <summary>
/// An org with Jeff (Admin), Amanda (Member) and Gus (Guest); agent jules (echo); shared room G =
/// {Jeff, Amanda} with jules; Jeff's private room PJ with jules; and one thread in each.
/// </summary>
public sealed record Family(Guid Jeff, Guid Amanda, Guid Gus, Guid G, Guid PJ, Guid GThread, Guid PJThread);

public static class RoomTestData
{
    public static async Task CreateAgentAsync(this MeshsteadFixture f, Guid admin, string id = "jules", string provider = "echo", string displayName = "Jules", string soul = "# Jules",
        string[]? tools = null, int? contextWindow = null, string? role = null) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { id, displayName, soul, provider, model = "m", tools, contextWindow, role }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

    public static async Task<Guid> CreateSharedRoomAsync(this MeshsteadFixture f, Guid admin, string name, Guid[] people, string[] agents)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name, people, agents }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        return (await r.ReadAsJsonAsync<RoomRef>())!.RoomId;
    }

    public static async Task<Guid> PrivateRoomAsync(this MeshsteadFixture f, Guid person, string agent = "jules")
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/agents/{agent}/private-room"); s.StatusCodeShouldBe(200); });
        return (await r.ReadAsJsonAsync<RoomRef>())!.RoomId;
    }

    public static async Task<Guid> StartThreadAsync(this MeshsteadFixture f, Guid person, Guid room, string title = "Chat")
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { title }).ToUrl($"/api/rooms/{room}/threads"); s.StatusCodeShouldBe(201); });
        return (await r.ReadAsJsonAsync<ThreadRef>())!.ThreadId;
    }

    /// <summary><paramref name="tools"/>: the tools jules may call (none by default).</summary>
    public static async Task<Family> FamilyAsync(this MeshsteadFixture f, string provider = "echo", string[]? tools = null)
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var amanda = (await f.AddPersonAsync(setup.PersonId, "Amanda")).PersonId;
        var gus = (await f.AddPersonAsync(setup.PersonId, "Gus", Meshstead.Orgs.OrgRole.Guest)).PersonId;
        await f.CreateAgentAsync(setup.PersonId, provider: provider, tools: tools);
        var g = await f.CreateSharedRoomAsync(setup.PersonId, "Family", [setup.PersonId, amanda], ["jules"]);
        var pj = await f.PrivateRoomAsync(setup.PersonId);
        var gThread = await f.StartThreadAsync(setup.PersonId, g);
        var pjThread = await f.StartThreadAsync(setup.PersonId, pj);
        return new Family(setup.PersonId, amanda, gus, g, pj, gThread, pjThread);
    }

    /// <summary>
    /// Test-only: makes sure a thread stream exists under <paramref name="thread"/>, as a started chat would. A tool call for a
    /// thread that does not exist is not run, so a test that calls a tool for an id of its own makes the thread first.
    /// </summary>
    public static async Task EnsureThreadAsync(this MeshsteadFixture f, Guid thread)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        if (await session.Events.FetchStreamStateAsync(thread) is not null) return;
        session.Events.StartStream<ConversationThread>(thread, new ThreadStarted(thread, Guid.NewGuid(), Guid.NewGuid(), "Chat", Guid.NewGuid()));
        await session.SaveChangesAsync();
    }

    public static async Task WorkTagRuleAsync(this MeshsteadFixture f, Guid jeff) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = new[] { jeff } } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    /// <summary>Test-only: appends a MessagePosted straight to the thread stream, bypassing the API.</summary>
    public static async Task<Guid> SeedMessageAsync(this MeshsteadFixture f, Guid threadId, Guid author, string text,
        string[]? tags = null, string? scope = null, Guid[]? sharedWith = null)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var thread = (await session.LoadAsync<ConversationThread>(threadId))!;
        var id = Guid.NewGuid();
        session.Events.Append(threadId, new MessagePosted(
            id, threadId, thread.RoomId, thread.OrgId, AuthorKind.Person, author.ToString(), text,
            scope ?? $"room:{thread.RoomId}", [.. tags ?? []], [.. sharedWith ?? []], false, DateTimeOffset.UtcNow, null));
        await session.SaveChangesAsync();
        return id;
    }

    public static async Task<List<JsonElement>> MessagesAsync(this MeshsteadFixture f, Guid person, Guid thread, int expect = 200, int? last = null)
    {
        var url = $"/api/threads/{thread}/messages" + (last is { } n ? $"?last={n}" : "");
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.StatusCodeShouldBe(expect); });
        if (expect != 200) return [];
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    public static IEnumerable<string> Texts(this IEnumerable<JsonElement> messages) =>
        messages.Select(m => m.GetProperty("text").GetString()!);
}
