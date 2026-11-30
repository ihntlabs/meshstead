using System.Text.Json;
using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Memories;

[Collection("meshstead")]
public class KnownListTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<JsonElement> PageAsync(Guid person, string query = "")
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/me/known" + query); s.StatusCodeShouldBe(200); });
        return JsonDocument.Parse(await r.ReadAsTextAsync()).RootElement.Clone();
    }

    private static string[] Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString()!)];
    private static string? Next(JsonElement page) => page.GetProperty("next").ValueKind == JsonValueKind.Null ? null : page.GetProperty("next").GetString();

    private async Task SeedAsync(Action<IDocumentSession> seed)
    {
        await using var s = f.Host.DocumentStore().LightweightSession();
        seed(s);
        await s.SaveChangesAsync();
    }

    [Fact]
    public async Task the_list_is_notes_and_learned_newest_first_in_pages_of_fifty()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var msg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Many things.");
        var t0 = f.Clock.GetUtcNow();
        await SeedAsync(s =>
        {
            for (var i = 0; i < 40; i++)
            {
                s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = org, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff, Text = $"Note {i}", At = t0.AddMinutes(-2 * i) });
                s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                    Text = $"Fact {i}", Sources = [msg], At = t0.AddMinutes(-2 * i - 1) });
            }
        });

        var first = await PageAsync(fam.Jeff);
        Ids(first).Length.ShouldBe(50);
        var kinds = first.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("kind").GetString()).Distinct().ToList();
        kinds.ShouldBe(["note", "learned"], ignoreOrder: true);
        var times = first.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("at").GetDateTimeOffset()).ToList();
        times.ShouldBe(times.OrderByDescending(t => t).ToList());
        var second = await PageAsync(fam.Jeff, $"?after={Uri.EscapeDataString(Next(first).ShouldNotBeNull())}");
        Ids(second).Length.ShouldBe(30);
        Next(second).ShouldBeNull();
        Ids(first).Concat(Ids(second)).Distinct().Count().ShouldBe(80);
    }

    [Fact]
    public async Task search_and_filters_narrow_it()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var pj = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Horses.");
        var g = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Room things.");
        var now = f.Clock.GetUtcNow();
        await SeedAsync(s =>
        {
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread, Text = "Mia loves horses.", Sources = [pj], At = now });
            s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = org, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff, Text = "Book horse-riding lessons.", At = now });
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "scout", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread, Text = "Scout knows the router.", Sources = [pj], At = now });
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread, Text = "The room ships Fridays.", Sources = [g], At = now });
        });

        Texts(await PageAsync(fam.Jeff, "?q=horses")).ShouldBe(["Mia loves horses.", "Book horse-riding lessons."], ignoreOrder: true);
        Texts(await PageAsync(fam.Jeff, "?q=%22-or")).ShouldBeEmpty("search syntax is not an error");
        Texts(await PageAsync(fam.Jeff, "?agent=scout")).ShouldBe(["Scout knows the router."]);
        Texts(await PageAsync(fam.Jeff, $"?from=room:{fam.G}")).ShouldBe(["The room ships Fridays."]);
    }

    private static string[] Texts(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("text").GetString()!)];

    [Fact]
    public async Task paging_never_shows_what_the_caller_cannot_read()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { new { tag = "hr", visibleOnlyTo = new[] { fam.Amanda } } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });
        var hidden = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "HR matter.", tags: ["hr"]);
        var open = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "Open matter.");
        var now = f.Clock.GetUtcNow();
        await SeedAsync(s =>
        {
            for (var i = 0; i < 60; i++)
                s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread, Text = $"Hidden {i}", Sources = [hidden], At = now.AddMinutes(-i) });
            for (var i = 0; i < 10; i++)
                s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread, Text = $"Open {i}", Sources = [open], At = now.AddMinutes(-100 - i) });
        });

        var page = await PageAsync(fam.Jeff);
        Texts(page).ShouldAllBe(t => t.StartsWith("Open "));
        Texts(page).Length.ShouldBe(10);
        Next(page).ShouldBeNull();
    }

    [Fact]
    public async Task a_note_beyond_the_first_page_can_be_edited_and_forgotten()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var oldest = Guid.NewGuid();
        var now = f.Clock.GetUtcNow();
        await SeedAsync(s =>
        {
            for (var i = 0; i < 59; i++)
                s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = org, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff, Text = $"Note {i}", At = now.AddMinutes(-i) });
            s.Insert(new Memory { Id = oldest, OrgId = org, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff, Text = "The oldest note.", At = now.AddDays(-30) });
        });

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new { text = "The oldest note, edited." }).ToUrl($"/api/me/memories/{oldest}"); s.StatusCodeShouldBe(200); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Delete.Url($"/api/me/memories/{oldest}"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/me/memories/{oldest}"); s.StatusCodeShouldBe(204); });
    }

    [Fact]
    public async Task facts_saved_in_the_same_instant_are_neither_skipped_nor_repeated_across_pages()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var msg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Batch.");
        var t0 = f.Clock.GetUtcNow();
        // One learning run saves its facts with one time, to the microsecond (MemoryLearner): a page may end inside them.
        var tied = KnownQuery.Micro(t0.AddMinutes(-60).AddTicks(7));
        await SeedAsync(s =>
        {
            for (var i = 0; i < 49; i++)
                s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = org, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff, Text = $"Note {i}", At = t0.AddMinutes(-i) });
            for (var i = 0; i < 4; i++)
                s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                    Text = $"Tied {i}", Sources = [msg], At = tied });
        });

        var first = await PageAsync(fam.Jeff);
        var second = await PageAsync(fam.Jeff, $"?after={Uri.EscapeDataString(Next(first).ShouldNotBeNull())}");
        Ids(first).Concat(Ids(second)).Distinct().Count().ShouldBe(53);
        Ids(first).Length.ShouldBe(50);
        Ids(second).Length.ShouldBe(3);
    }

    [Fact]
    public async Task a_search_with_a_null_character_is_not_an_error()
    {
        var fam = await f.FamilyAsync();
        await PageAsync(fam.Jeff, "?q=a%00b");
    }

    [Fact]
    public async Task under_everyone_here_a_fact_from_a_chat_you_are_not_in_does_not_name_it()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var amandaRoom = await f.PrivateRoomAsync(fam.Amanda);
        var amandaThread = await f.StartThreadAsync(fam.Amanda, amandaRoom);
        var msg = await f.SeedMessageAsync(amandaThread, fam.Amanda, "Our anniversary is in June.");
        await SeedAsync(s => s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"person:{fam.Amanda}", ThreadId = amandaThread,
            Text = "Amanda's anniversary is in June.", Sources = [msg], At = f.Clock.GetUtcNow() }));
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new { everyone = true }).ToUrl("/api/admin/memory-reach"); s.StatusCodeShouldBe(204); });

        var item = (await PageAsync(fam.Jeff)).GetProperty("items").EnumerateArray().Single(e => e.GetProperty("text").GetString() == "Amanda's anniversary is in June.");
        var from = item.GetProperty("from");
        from.GetProperty("kind").GetString().ShouldBe("elsewhere");
        from.GetProperty("roomName").GetString().ShouldBe("");
        from.GetProperty("threadId").GetGuid().ShouldBe(Guid.Empty);
    }

    private async Task<JsonElement[]> RememberedAsync(Guid person, Guid thread, int expect = 200)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/remembered"); s.StatusCodeShouldBe(expect); });
        return expect == 200 ? [.. JsonDocument.Parse(await r.ReadAsTextAsync()).RootElement.Clone().EnumerateArray()] : [];
    }

    private Task MarkAsync(Guid person, Guid id, bool basic, int expect) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Put.Json(new { basic }).ToUrl($"/api/me/known/{id}/basic"); s.StatusCodeShouldBe(expect); });

    [Fact]
    public async Task the_remembered_line_is_for_the_people_of_that_chat()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var pj = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Finn turns 4 in December.");
        var g = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "We ship on Fridays.");
        await f.TagRuleAsync(fam.Jeff, "hr", fam.Jeff);
        var hr = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "My review is Monday.", tags: ["hr"]);
        var now = f.Clock.GetUtcNow();
        await SeedAsync(s =>
        {
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Finn turns 4 in December.", Sources = [pj], About = fam.Jeff, Basic = true, At = now.AddMinutes(-1) });
            s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = org, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff,
                Text = "Jeff's dog is Biscuit.", ThreadId = fam.PJThread, At = now });
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Jeff ships on Fridays.", Sources = [g], About = fam.Jeff, At = now });
            // Each store's own admission for the caller, past the member gate: Amanda is in G and still reads neither.
            s.Insert(new LearnedMemory { Id = Guid.NewGuid(), OrgId = org, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Jeff's review is Monday.", Sources = [hr], About = fam.Jeff, At = now.AddMinutes(-2) });
            s.Insert(new Memory { Id = Guid.NewGuid(), OrgId = org, Scope = $"room:{fam.G}", Agent = "jules", SavedBy = fam.Jeff,
                Text = "The review is confidential.", Tags = ["hr"], ThreadId = fam.GThread, At = now.AddMinutes(-3) });
        });

        var mine = await RememberedAsync(fam.Jeff, fam.PJThread);
        mine.Select(e => e.GetProperty("text").GetString()).ShouldBe(["Finn turns 4 in December.", "Jeff's dog is Biscuit."]);
        mine[0].GetProperty("kind").GetString().ShouldBe("learned");
        mine[0].GetProperty("agent").GetString().ShouldBe("jules");
        mine[0].GetProperty("basic").GetBoolean().ShouldBeTrue();
        mine[0].GetProperty("canMark").GetBoolean().ShouldBeTrue();
        mine[1].GetProperty("basic").GetBoolean().ShouldBeFalse();
        mine[1].GetProperty("canMark").GetBoolean().ShouldBeTrue();
        await RememberedAsync(fam.Amanda, fam.PJThread, expect: 404);

        (await RememberedAsync(fam.Jeff, fam.GThread)).Length.ShouldBe(3);
        var room = (await RememberedAsync(fam.Amanda, fam.GThread)).ShouldHaveSingleItem();
        room.GetProperty("text").GetString().ShouldBe("Jeff ships on Fridays.");
        room.GetProperty("canMark").GetBoolean().ShouldBeFalse();
        // A room's memory is neither shared in someone's rooms nor private: it has no label.
        room.GetProperty("basic").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task only_its_person_flips_a_memory()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var admin = (await f.AddPersonAsync(fam.Jeff, "Ada", OrgRole.Admin)).PersonId;
        var pj = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Finn turns 4 in December.");
        var g = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "We ship on Fridays.");
        await f.TagRuleAsync(fam.Jeff, "jeff-mail", fam.Jeff);
        Guid fact = Guid.NewGuid(), roomFact = Guid.NewGuid(), aboutAmanda = Guid.NewGuid(), tagged = Guid.NewGuid();
        await SeedAsync(s =>
        {
            s.Insert(new LearnedMemory { Id = aboutAmanda, OrgId = org, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Amanda is planning a surprise.", Sources = [pj], About = fam.Amanda, At = f.Clock.GetUtcNow() });
            s.Insert(new Memory { Id = tagged, OrgId = org, Scope = $"person:{fam.Jeff}", Agent = "jules", SavedBy = fam.Jeff,
                Text = "Jeff flies to Denver on Friday.", Tags = ["jeff-mail"], ThreadId = fam.PJThread, At = f.Clock.GetUtcNow() });
            s.Insert(new LearnedMemory { Id = fact, OrgId = org, Agent = "jules", Home = $"person:{fam.Jeff}", ThreadId = fam.PJThread,
                Text = "Finn turns 4 in December.", Sources = [pj], About = fam.Jeff, Basic = true, At = f.Clock.GetUtcNow() });
            s.Insert(new LearnedMemory { Id = roomFact, OrgId = org, Agent = "jules", Home = $"room:{fam.G}", ThreadId = fam.GThread,
                Text = "Jeff ships on Fridays.", Sources = [g], About = fam.Jeff, At = f.Clock.GetUtcNow() });
        });

        async Task<bool> GivenInGAsync()
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(org), CancellationToken.None);
            var ctx = new TurnContext(new OrgId(org), new RoomId(fam.G), new ThreadId(fam.GThread), new PersonId(fam.Amanda),
                new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) }, new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));
            var recalled = await scope.ServiceProvider.GetRequiredService<LearnedStore>().RecallAsync(ctx, snapshot, "", null, null, CancellationToken.None);
            return recalled.Memories.Any(m => m.Id == fact);
        }

        (await GivenInGAsync()).ShouldBeTrue();
        await MarkAsync(fam.Jeff, fact, false, 204);
        (await GivenInGAsync()).ShouldBeFalse();
        await MarkAsync(fam.Jeff, fact, true, 204);
        (await GivenInGAsync()).ShouldBeTrue();

        await MarkAsync(fam.Amanda, fact, false, 404);
        await MarkAsync(admin, fact, false, 404);
        await MarkAsync(fam.Jeff, roomFact, true, 404);
        // Only a fact about him, and never a note that carries what a tag rule guards.
        await MarkAsync(fam.Jeff, aboutAmanda, true, 404);
        await MarkAsync(fam.Jeff, tagged, true, 404);
        await using var q = f.Query();
        (await q.LoadAsync<LearnedMemory>(fact)).ShouldNotBeNull().Basic.ShouldBeTrue();
        (await q.LoadAsync<LearnedMemory>(roomFact)).ShouldNotBeNull().Basic.ShouldBeFalse();
    }
}
