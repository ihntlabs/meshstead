using System.Text.Json;
using Marten;
using Meshstead.Memories;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Memories;

[Collection("meshstead")]
public class LearnedPageTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task a_person_sees_and_forgets_what_was_learned_from_what_they_may_read()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "My dog is Rex.");
        var gMsg = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "We deploy on Tuesdays.");
        var now = f.Clock.GetUtcNow();

        var privId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = privId, OrgId = orgId, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Jeff's dog is Rex.", Sources = [pjMsg], About = fam.Jeff, At = now.AddMinutes(-1),
            });
            s.Insert(new LearnedMemory
            {
                Id = roomId, OrgId = orgId, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Team deploys on Tuesdays.", Sources = [gMsg], At = now,
            });
            await s.SaveChangesAsync();
        }

        async Task<List<JsonElement>> LearnedAsync(Guid person)
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/me/learned"); s.StatusCodeShouldBe(200); });
            using var doc = JsonDocument.Parse(await r.ReadAsTextAsync());
            return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
        }

        // Jeff sees both newest first (G, then private), with source metadata
        var jeffList = await LearnedAsync(fam.Jeff);
        jeffList.Count.ShouldBe(2);
        jeffList[0].GetProperty("id").GetGuid().ShouldBe(roomId);
        jeffList[0].GetProperty("from").GetProperty("kind").GetString().ShouldBe("room");
        jeffList[0].GetProperty("from").GetProperty("roomId").GetGuid().ShouldBe(fam.G);
        jeffList[0].GetProperty("from").GetProperty("roomName").GetString().ShouldBe("Family");
        jeffList[0].GetProperty("from").GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);

        jeffList[1].GetProperty("id").GetGuid().ShouldBe(privId);
        jeffList[1].GetProperty("from").GetProperty("kind").GetString().ShouldBe("private");
        jeffList[1].GetProperty("from").GetProperty("roomId").GetGuid().ShouldBe(fam.PJ);
        jeffList[1].GetProperty("from").GetProperty("threadId").GetGuid().ShouldBe(fam.PJThread);

        // Amanda sees only G's memory
        var amandaList = await LearnedAsync(fam.Amanda);
        amandaList.ShouldHaveSingleItem().GetProperty("id").GetGuid().ShouldBe(roomId);

        // Gus (not in G) gets 404 deleting G's memory
        await f.Host.Scenario(s => { s.AsPerson(fam.Gus); s.Delete.Url($"/api/me/learned/{roomId}"); s.StatusCodeShouldBe(404); });
        (await LearnedAsync(fam.Amanda)).ShouldHaveSingleItem();

        // Jeff forgets G's memory -> 204, gone for Amanda too, ForgottenSource written per source, re-delete 404
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/me/learned/{roomId}"); s.StatusCodeShouldBe(204); });
        (await LearnedAsync(fam.Amanda)).ShouldBeEmpty();
        (await LearnedAsync(fam.Jeff)).ShouldHaveSingleItem().GetProperty("id").GetGuid().ShouldBe(privId);
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/me/learned/{roomId}"); s.StatusCodeShouldBe(404); });

        await using var q = f.Query();
        (await q.LoadAsync<LearnedMemory>(roomId)).ShouldBeNull();
        (await q.LoadAsync<ForgottenSource>(ForgottenSource.IdFor("jules", gMsg))).ShouldNotBeNull();
    }
}
