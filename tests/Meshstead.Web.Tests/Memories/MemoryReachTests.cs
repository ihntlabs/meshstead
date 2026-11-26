using System.Text.Json;
using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.AI;

namespace Meshstead.Web.Tests.Memories;

[Collection("meshstead")]
public class MemoryReachTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync()
    {
        f.Model.Reset();
        return ValueTask.CompletedTask;
    }

    private Task SetReachAsync(Guid admin, bool everyone, int status = 204) =>
        f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(new { everyone }).ToUrl("/api/admin/memory-reach"); s.StatusCodeShouldBe(status); });

    [Fact]
    public async Task everyone_here_lets_an_agent_use_what_anyone_told_it_anywhere()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var amandaRoom = await f.PrivateRoomAsync(fam.Amanda);
        var amandaThread = await f.StartThreadAsync(fam.Amanda, amandaRoom);
        var amandaMsg = await f.SeedMessageAsync(amandaThread, fam.Amanda, "Our anniversary is in June.");
        await f.WorkTagRuleAsync(fam.Jeff);
        var taggedMsg = await f.SeedMessageAsync(amandaThread, fam.Amanda, "Work: the anniversary plan.", tags: ["work"]);
        var now = f.Clock.GetUtcNow();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Amanda}", ThreadId = amandaThread,
                Text = "Amanda's anniversary is in June.", Sources = [amandaMsg], About = fam.Amanda, At = now.AddMinutes(-2) });
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "scout", Home = $"person:{fam.Amanda}", ThreadId = amandaThread,
                Text = "Scout: the anniversary QZX.", Sources = [amandaMsg], At = now.AddMinutes(-2) });
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Amanda}", ThreadId = Guid.NewGuid(),
                Text = "The anniversary is gone WXY.", Sources = [Guid.NewGuid()], At = now.AddMinutes(-2) });
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Agent = "jules", Home = $"person:{fam.Amanda}", ThreadId = amandaThread,
                Text = "The anniversary is tagged TGX.", Sources = [taggedMsg], At = now.AddMinutes(-2) });
            s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = orgId, Scope = $"person:{fam.Amanda}", Agent = "jules", SavedBy = fam.Amanda,
                Text = "Amanda's note: dinner at Luigi's.", At = now.AddMinutes(-1) });
            await s.SaveChangesAsync();
        }

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules when is the anniversary?");
        f.Model.Calls[^1].ShouldNotContain(m => m.Text.Contains("Amanda's anniversary is in June."), "where it was said: not Jeff's to read");

        await SetReachAsync(fam.Jeff, everyone: true);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules when is the anniversary?");
        var call = f.Model.Calls[^1];
        call.ShouldContain(m => m.Text.Contains("Amanda's anniversary is in June."));
        call.ShouldContain(m => m.Text.Contains("Amanda's note: dinner at Luigi's."));
        call.ShouldNotContain(m => m.Text.Contains("QZX"), "each agent's memory stays its own");
        call.ShouldNotContain(m => m.Text.Contains("WXY"), "a source that no longer exists admits nothing");
        call.ShouldNotContain(m => m.Text.Contains("TGX"), "a tagged source admits nothing, even here");

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules when is the anniversary?");
        f.Model.Calls[^1].ShouldContain(m => m.Text.Contains("Amanda's anniversary is in June."));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().Last().ReadPrivate.ShouldBeFalse("nothing is private because of memory");

        await SetReachAsync(fam.Jeff, everyone: false);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules when is the anniversary?");
        f.Model.Calls[^1].ShouldNotContain(m => m.Text.Contains("Amanda's anniversary is in June."));
    }

    [Fact]
    public async Task only_an_admin_sets_memory_reach()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        await SetReachAsync(fam.Amanda, everyone: true, status: 403);
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(JsonDocument.Parse("{}").RootElement).ToUrl("/api/admin/memory-reach"); s.StatusCodeShouldBe(400); });
        await SetReachAsync(fam.Jeff, everyone: true);
        await SetReachAsync(fam.Jeff, everyone: true);

        await using var q = f.Query();
        (await q.LoadAsync<Organization>(orgId)).ShouldNotBeNull().MemoryReachEveryone.ShouldBeTrue();
        (await q.Query<OrgAudit>().CountAsync(a => a.OrgId == orgId && a.Kind == OrgAuditKind.MemoryReachEveryone)).ShouldBe(1, "one row per change");
        var view = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/memory-reach"); s.StatusCodeShouldBe(200); });
        JsonDocument.Parse(await view.ReadAsTextAsync()).RootElement.GetProperty("everyone").GetBoolean().ShouldBeTrue();
    }
}
