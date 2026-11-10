using System.Text.Json;
using Porchlight.Rooms;

namespace Porchlight.Web.Tests;

public sealed record RoomRef(Guid RoomId);
public sealed record ThreadRef(Guid ThreadId);

/// <summary>
/// A circle with Jeff (Admin), Amanda (Member) and Gus (Guest); agent jules (echo); group room G =
/// {Jeff, Amanda} with jules; Jeff's private room PJ with jules; and one thread in each.
/// </summary>
public sealed record Family(Guid Jeff, Guid Amanda, Guid Gus, Guid G, Guid PJ, Guid GThread, Guid PJThread);

public static class RoomTestData
{
    public static async Task CreateAgentAsync(this PorchlightFixture f, Guid admin, string id = "jules", string provider = "echo", string displayName = "Jules", string soul = "# Jules") =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { id, displayName, soul, provider, model = "m" }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

    public static async Task<Guid> CreateGroupRoomAsync(this PorchlightFixture f, Guid admin, string name, Guid[] people, string[] agents, string? defaultAgent)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name, people, agents, defaultAgent }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        return (await r.ReadAsJsonAsync<RoomRef>())!.RoomId;
    }

    public static async Task<Guid> PrivateRoomAsync(this PorchlightFixture f, Guid person, string agent = "jules")
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/agents/{agent}/private-room"); s.StatusCodeShouldBe(200); });
        return (await r.ReadAsJsonAsync<RoomRef>())!.RoomId;
    }

    public static async Task<Guid> StartThreadAsync(this PorchlightFixture f, Guid person, Guid room, string title = "Chat")
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { title }).ToUrl($"/api/rooms/{room}/threads"); s.StatusCodeShouldBe(201); });
        return (await r.ReadAsJsonAsync<ThreadRef>())!.ThreadId;
    }

    public static async Task<Family> FamilyAsync(this PorchlightFixture f, string? groupDefaultAgent = null, string provider = "echo")
    {
        var setup = await f.SetupCircleAsync("Jeff");
        var amanda = (await f.AddPersonAsync(setup.PersonId, "Amanda")).PersonId;
        var gus = (await f.AddPersonAsync(setup.PersonId, "Gus", Porchlight.Circles.CircleRole.Guest)).PersonId;
        await f.CreateAgentAsync(setup.PersonId, provider: provider);
        var g = await f.CreateGroupRoomAsync(setup.PersonId, "Family", [setup.PersonId, amanda], ["jules"], groupDefaultAgent);
        var pj = await f.PrivateRoomAsync(setup.PersonId);
        var gThread = await f.StartThreadAsync(setup.PersonId, g);
        var pjThread = await f.StartThreadAsync(setup.PersonId, pj);
        return new Family(setup.PersonId, amanda, gus, g, pj, gThread, pjThread);
    }

    public static async Task EmployerWallAsync(this PorchlightFixture f, Guid jeff) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new[] { new { tag = "employer", visibleOnlyTo = new[] { jeff } } }).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    /// <summary>Test-only: appends a MessagePosted straight to the thread stream, bypassing the API.</summary>
    public static async Task<Guid> SeedMessageAsync(this PorchlightFixture f, Guid threadId, Guid author, string text,
        string[]? tags = null, string? scope = null, Guid[]? sharedWith = null)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var thread = (await session.LoadAsync<ConversationThread>(threadId))!;
        var id = Guid.NewGuid();
        session.Events.Append(threadId, new MessagePosted(
            id, threadId, thread.RoomId, thread.CircleId, AuthorKind.Person, author.ToString(), text,
            scope ?? $"room:{thread.RoomId}", [.. tags ?? []], [.. sharedWith ?? []], false, DateTimeOffset.UtcNow, null));
        await session.SaveChangesAsync();
        return id;
    }

    public static async Task<List<JsonElement>> MessagesAsync(this PorchlightFixture f, Guid person, Guid thread, int expect = 200, int? last = null)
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
