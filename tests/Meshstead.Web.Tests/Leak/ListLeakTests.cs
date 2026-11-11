using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Tools;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, lists: a list reaches a turn only when everyone the turn speaks to may see it, and a result never
/// mixes scopes. Asserted on the tool's own result and, for a turn, on <see cref="TurnTestData.Everything"/>.
/// </summary>
[Collection("meshstead")]
public class ListLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Args(object o) => JsonSerializer.Serialize(o);

    [Fact]
    public async Task a_group_turn_never_reads_a_private_list()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["list_read"]);
        var circle = await f.CircleOfAsync(fam.Jeff);
        await f.SeedListAsync(circle, $"person:{fam.Jeff}", "Todo", fam.Jeff, "ring for Amanda");

        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "list_read", "{}"), new FakeCall("c2", "list_read", """{"name":"Todo"}""")]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what's on my list?");

        var results = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ToList();
        results.Count.ShouldBe(2);
        results.ShouldAllBe(r => !r.Content.Contains("ring for Amanda"));
        results.Single(r => r.CallId == "c2").Outcome.ShouldBe(ToolOutcome.Failed);
        f.Model.Calls[1].Everything().ShouldNotContain(t => t.Contains("ring for Amanda"));
    }

    [Fact]
    public async Task reading_another_rooms_list_keeps_that_rooms_scope()
    {
        var fam = await f.FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var k = await f.CreateGroupRoomAsync(fam.Jeff, "Just me", [fam.Jeff], ["jules"]);
        await f.SeedListAsync(circle, $"room:{k}", "Plans", fam.Jeff, "camping");
        var jeffAlone = new Where(circle, fam.PJ, fam.Jeff, [fam.Jeff]);

        var reply = await f.ExecutedListAsync(jeffAlone.ListCall("list_read", Args(new { name = "Plans" })));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldContain("camping");
        reply.Scope.ShouldBe($"room:{k}");
        reply.Scope.ShouldNotBe($"room:{fam.PJ}");
        reply.Scope.ShouldNotBe($"person:{fam.Jeff}");
    }

    [Fact]
    public async Task reading_without_a_name_returns_only_home_lists()
    {
        var fam = await f.FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        await f.SeedListAsync(circle, $"person:{fam.Jeff}", "Todo", fam.Jeff, "call the vet");
        await f.SeedListAsync(circle, $"room:{fam.G}", "Shopping", fam.Amanda, "oat milk");
        var jeffAlone = new Where(circle, fam.PJ, fam.Jeff, [fam.Jeff]);

        var reply = await f.ExecutedListAsync(jeffAlone.ListCall("list_read", "{}"));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldContain("Todo");
        reply.Content.ShouldContain("call the vet");
        reply.Content.ShouldContain("1 other list");
        reply.Content.ShouldNotContain("Shopping");
        reply.Content.ShouldNotContain("oat milk");
        reply.Scope.ShouldBe($"person:{fam.Jeff}");
    }

    [Fact]
    public async Task a_removed_member_no_longer_reads_the_rooms_list()
    {
        var fam = await f.FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var k = await f.CreateGroupRoomAsync(fam.Jeff, "Planning", [fam.Jeff, fam.Amanda], ["jules"]);
        await f.SeedListAsync(circle, $"room:{k}", "Plans", fam.Jeff, "surprise party");
        var pa = await f.PrivateRoomAsync(fam.Amanda);
        var amandaAlone = new Where(circle, pa, fam.Amanda, [fam.Amanda]);

        var before = await f.ExecutedListAsync(amandaAlone.ListCall("list_read", Args(new { name = "Plans" })));
        before.Outcome.ShouldBe(ToolOutcome.Succeeded);
        before.Content.ShouldContain("surprise party");
        (await f.ExecutedListAsync(amandaAlone.ListCall("list_read", "{}"))).Content.ShouldContain("1 other list");

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{k}/people"); s.StatusCodeShouldBe(204); });

        var after = await f.ExecutedListAsync(amandaAlone.ListCall("list_read", Args(new { name = "Plans" })));
        after.Outcome.ShouldBe(ToolOutcome.Failed);
        after.Content.ShouldNotContain("surprise party");
        var all = await f.ExecutedListAsync(amandaAlone.ListCall("list_read", "{}"));
        all.Content.ShouldNotContain("surprise party");
        all.Content.ShouldNotContain("other list");
        // Nor may she change it.
        var add = await f.ExecuteListAsync(amandaAlone.ListCall("list_add", Args(new { name = "Plans", items = new[] { "cake" } })));
        add.ShouldBeOfType<Meshstead.Messages.ToolExecuted>().Scope.ShouldBe($"person:{fam.Amanda}", "a new list of her own, not the room's");
        (await f.AllListsAsync()).Single(l => l.Scope == $"room:{k}").Items.Select(i => i.Text).ShouldBe(["surprise party"]);
    }
}
