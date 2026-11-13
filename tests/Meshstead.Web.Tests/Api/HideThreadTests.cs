using System.Text.Json;
using Marten;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class HideThreadTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task HideAsync(Guid person, Guid thread, int status) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Put.Url($"/api/threads/{thread}/hidden"); s.StatusCodeShouldBe(status); });

    private Task UnhideAsync(Guid person, Guid thread, int status) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Delete.Url($"/api/threads/{thread}/hidden"); s.StatusCodeShouldBe(status); });

    private async Task<List<Guid>> ThreadIdsAsync(Guid person, Guid room, bool? hidden = null)
    {
        var url = $"/api/rooms/{room}/threads" + (hidden is null ? "" : $"?hidden={hidden.Value.ToString().ToLowerInvariant()}");
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(t => t.GetProperty("id").GetGuid()).ToList();
    }

    /// <summary>Waits for the turn running in <paramref name="thread"/> to finish and returns the agent's reply.</summary>
    private async Task<MessageRecord> WaitAgentMessageAsync(Guid thread)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var reply = (await f.AgentMessagesAsync(thread)).SingleOrDefault();
            if (reply is not null) return reply;
            if (DateTime.UtcNow > until) throw new TimeoutException("The turn had not finished.");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task hiding_a_chat_hides_it_for_one_person_and_deletes_nothing()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "@jules hi" }).ToUrl($"/api/threads/{fam.GThread}/messages");
            s.StatusCodeShouldBe(202);
        });

        await HideAsync(fam.Amanda, fam.GThread, 204); // while the turn is still running

        var reply = await WaitAgentMessageAsync(fam.GThread); // the running turn still completes
        reply.Text.ShouldNotBeNullOrWhiteSpace();

        var amanda = await ThreadIdsAsync(fam.Amanda, fam.G);
        amanda.ShouldNotContain(fam.GThread);
        (await ThreadIdsAsync(fam.Amanda, fam.G, hidden: true)).ShouldContain(fam.GThread);
        (await ThreadIdsAsync(fam.Jeff, fam.G)).ShouldContain(fam.GThread); // the other member still sees it

        (await f.MessagesAsync(fam.Amanda, fam.GThread)).Texts().ShouldContain("@jules hi"); // its messages still read
        (await f.MessagesAsync(fam.Jeff, fam.GThread)).Texts().ShouldContain("@jules hi");
    }

    [Fact]
    public async Task unhiding_brings_it_back()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await HideAsync(fam.Amanda, fam.GThread, 204);
        (await ThreadIdsAsync(fam.Amanda, fam.G)).ShouldNotContain(fam.GThread);

        await UnhideAsync(fam.Amanda, fam.GThread, 204);

        (await ThreadIdsAsync(fam.Amanda, fam.G)).ShouldContain(fam.GThread);
    }

    [Fact]
    public async Task two_people_hide_a_chat_separately_and_unhiding_is_one_persons_own()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await HideAsync(fam.Amanda, fam.GThread, 204);
        await HideAsync(fam.Jeff, fam.GThread, 204);
        await using (var q = f.Query())
            (await q.Query<HiddenThread>().Where(h => h.ThreadId == fam.GThread).CountAsync()).ShouldBe(2, "one record for each person");

        await UnhideAsync(fam.Amanda, fam.GThread, 204);

        (await ThreadIdsAsync(fam.Amanda, fam.G)).ShouldContain(fam.GThread);
        (await ThreadIdsAsync(fam.Jeff, fam.G)).ShouldNotContain(fam.GThread, "the other person still has it hidden");
        await using var after = f.Query();
        (await after.Query<HiddenThread>().Where(h => h.ThreadId == fam.GThread).ToListAsync()).ShouldHaveSingleItem().PersonId.ShouldBe(fam.Jeff);
    }

    [Fact]
    public async Task hiding_twice_is_fine()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await HideAsync(fam.Amanda, fam.GThread, 204);
        await HideAsync(fam.Amanda, fam.GThread, 204); // again: still fine

        (await ThreadIdsAsync(fam.Amanda, fam.G)).ShouldNotContain(fam.GThread);
        (await ThreadIdsAsync(fam.Amanda, fam.G, hidden: true)).ShouldContain(fam.GThread);
        await using var q = f.Query();
        (await q.Query<HiddenThread>().Where(h => h.ThreadId == fam.GThread).CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task an_outsider_cannot_hide_a_chat()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await HideAsync(fam.Gus, fam.GThread, 404);
        await UnhideAsync(fam.Gus, fam.GThread, 404);

        await using var q = f.Query();
        (await q.Query<HiddenThread>().ToListAsync()).ShouldBeEmpty();
        (await ThreadIdsAsync(fam.Amanda, fam.G)).ShouldContain(fam.GThread);
    }
}
