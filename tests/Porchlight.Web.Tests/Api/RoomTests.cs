using System.Text.Json;
using Porchlight.Rooms;

namespace Porchlight.Web.Tests.Api;

[Collection("porchlight")]
public class RoomTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<List<JsonElement>> Rooms(Guid person)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/rooms"); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private Task<IScenarioResult> Post(Guid person, Guid thread, string text, int expect) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(expect); });

    [Fact]
    public async Task member_sees_only_own_rooms()
    {
        var fam = await f.FamilyAsync();
        var amandaPrivate = await f.PrivateRoomAsync(fam.Amanda);

        (await Rooms(fam.Jeff)).Select(r => r.GetProperty("id").GetGuid()).ShouldBe([fam.G, fam.PJ], ignoreOrder: true);
        (await Rooms(fam.Amanda)).Select(r => r.GetProperty("id").GetGuid()).ShouldBe([fam.G, amandaPrivate], ignoreOrder: true);
        (await Rooms(fam.Gus)).ShouldBeEmpty();

        var g = (await Rooms(fam.Jeff)).Single(r => r.GetProperty("id").GetGuid() == fam.G);
        g.GetProperty("kind").GetString().ShouldBe("Group");
        g.GetProperty("name").GetString().ShouldBe("Family");
        g.GetProperty("agents").EnumerateArray().Select(a => a.GetString()).ShouldBe(["jules"]);
        g.GetProperty("people").EnumerateArray().Select(p => p.GetGuid()).ShouldBe([fam.Jeff, fam.Amanda], ignoreOrder: true);
    }

    [Fact]
    public async Task private_room_is_idempotent()
    {
        var fam = await f.FamilyAsync();
        (await f.PrivateRoomAsync(fam.Jeff)).ShouldBe(fam.PJ);
        (await f.PrivateRoomAsync(fam.Jeff)).ShouldBe(fam.PJ);
        var amanda = await f.PrivateRoomAsync(fam.Amanda);
        amanda.ShouldNotBe(fam.PJ);

        await using var q = f.Query();
        (await q.Query<Room>().CountAsync(r => r.Kind == RoomKind.Private)).ShouldBe(2);
        var pj = (await q.LoadAsync<Room>(fam.PJ))!;
        pj.People.ShouldBe([fam.Jeff]);
        pj.Agents.ShouldBe(["jules"]);
        pj.DefaultAgent.ShouldBe("jules");
    }

    [Fact]
    public async Task private_room_for_unknown_agent_is_404()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Url("/api/agents/nobody/private-room"); s.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task non_member_gets_404_for_thread()
    {
        var fam = await f.FamilyAsync();

        await f.MessagesAsync(fam.Amanda, fam.PJThread, expect: 404);
        await Post(fam.Amanda, fam.PJThread, "hi", 404);
        await Post(fam.Amanda, fam.PJThread, new string('x', 64_001), 404);
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url($"/api/rooms/{fam.PJ}/threads"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Json(new { title = "x" }).ToUrl($"/api/rooms/{fam.PJ}/threads"); s.StatusCodeShouldBe(404); });
        await f.MessagesAsync(fam.Jeff, Guid.NewGuid(), expect: 404);
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url($"/api/rooms/{Guid.NewGuid()}/threads"); s.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task posted_message_author_is_caller()
    {
        var fam = await f.FamilyAsync();
        await Post(fam.Amanda, fam.GThread, "I am Jeff", 202);

        var m = (await f.MessagesAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem();
        m.GetProperty("authorKind").GetString().ShouldBe("Person");
        m.GetProperty("authorId").GetString().ShouldBe(fam.Amanda.ToString());
        m.GetProperty("authorName").GetString().ShouldBe("Amanda");
        m.GetProperty("text").GetString().ShouldBe("I am Jeff");

        await using var q = f.Query();
        var record = (await q.Query<MessageRecord>().ToListAsync()).ShouldHaveSingleItem();
        record.AuthorId.ShouldBe(fam.Amanda.ToString());
        record.Scope.ShouldBe($"room:{fam.G}");
        record.Tags.ShouldBeEmpty();
        record.SharedWith.ShouldBeEmpty();
    }

    [Fact]
    public async Task oversized_message_is_rejected()
    {
        var fam = await f.FamilyAsync();
        await Post(fam.Jeff, fam.GThread, new string('x', 64_001), 400);
        await Post(fam.Jeff, fam.GThread, "", 400);
        await Post(fam.Jeff, fam.GThread, new string('x', 64_000), 202);
        (await f.MessagesAsync(fam.Jeff, fam.GThread)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task concurrent_posts_to_one_thread_all_land()
    {
        var fam = await f.FamilyAsync();
        var posts = Enumerable.Range(1, 20).Select(i => f.Host.Scenario(s =>
        {
            s.AsPerson(i % 2 == 0 ? fam.Jeff : fam.Amanda);
            s.Post.Json(new { text = $"m{i}" }).ToUrl($"/api/threads/{fam.GThread}/messages");
            s.StatusCodeShouldBe(202);
        }));
        await Task.WhenAll(posts);

        var texts = (await f.MessagesAsync(fam.Jeff, fam.GThread)).Texts().ToList();
        texts.Count.ShouldBe(20);
        texts.ShouldBe(Enumerable.Range(1, 20).Select(i => $"m{i}"), ignoreOrder: true);
        await using var q = f.Query();
        var versions = (await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.GThread).Select(m => m.Version).ToListAsync()).Order().ToList();
        versions.Distinct().Count().ShouldBe(20); // a strict, gapless-per-message order exists
    }

    [Fact]
    public async Task history_returns_last_n_in_order()
    {
        var fam = await f.FamilyAsync();
        for (var i = 1; i <= 5; i++) await Post(fam.Jeff, fam.GThread, $"m{i}", 202);
        (await f.MessagesAsync(fam.Jeff, fam.GThread, last: 3)).Texts().ShouldBe(["m3", "m4", "m5"]);
        (await f.MessagesAsync(fam.Jeff, fam.GThread)).Texts().ShouldBe(["m1", "m2", "m3", "m4", "m5"]);
    }

    [Fact]
    public async Task threads_listed_for_members()
    {
        var fam = await f.FamilyAsync();
        var second = await f.StartThreadAsync(fam.Amanda, fam.G, "Holiday plans");
        var r = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url($"/api/rooms/{fam.G}/threads"); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        var threads = json.RootElement.EnumerateArray().ToList();
        threads.Select(t => t.GetProperty("id").GetGuid()).ShouldBe([fam.GThread, second], ignoreOrder: true);
        threads.Single(t => t.GetProperty("id").GetGuid() == second).GetProperty("title").GetString().ShouldBe("Holiday plans");
    }

    [Fact]
    public async Task room_admin_is_admin_only()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { name = "Sneaky", people = new[] { fam.Amanda }, agents = new[] { "jules" }, defaultAgent = "jules" }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Put.Json(new[] { fam.Amanda, fam.Gus }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task room_rejects_people_and_agents_outside_the_circle()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "X", people = new[] { fam.Jeff, Guid.NewGuid() }, agents = new[] { "jules" }, defaultAgent = "jules" }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "X", people = new[] { fam.Jeff }, agents = new[] { "nobody" }, defaultAgent = "nobody" }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { Guid.NewGuid() }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(400); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda }).ToUrl($"/api/rooms/{fam.PJ}/people"); s.StatusCodeShouldBe(400); });
    }

    [Fact]
    public async Task snapshot_includes_current_room_members()
    {
        var fam = await f.FamilyAsync();
        await using var q = f.Query();
        var circle = (await q.Query<Porchlight.Circles.Circle>().SingleAsync()).Id;
        using var scope = f.Host.Services.CreateScope();
        var snap = await scope.ServiceProvider.GetRequiredService<Porchlight.Circles.ICircleSnapshotSource>().GetAsync(new CircleId(circle), CancellationToken.None);
        snap.RoomMembers[new RoomId(fam.G)].ShouldBe(new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) });
        snap.RoomMembers[new RoomId(fam.PJ)].ShouldBe(new HashSet<PersonId> { new(fam.Jeff) });
    }
}
