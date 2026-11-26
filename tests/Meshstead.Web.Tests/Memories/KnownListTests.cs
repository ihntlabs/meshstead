using System.Text.Json;
using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;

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
}
