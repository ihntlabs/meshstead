using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Search;
using Meshstead.Tools;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The tool list the agent editor's picker reads. <c>web_search</c> says how to turn it on until the org has chosen a search service,
/// and says nothing once it has. The note is on the row, so the picker shows it under the tool's name.
/// </summary>
[Collection("meshstead")]
public class AdminToolsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Catalog(params ToolDefinition[] tools) : IToolCatalog
    {
        public IReadOnlyList<ToolDefinition> All { get; } = tools;
        public IReadOnlyList<ToolDefinition> For(IEnumerable<string> names) => All.Where(t => names.Contains(t.Name)).ToList();
        public IReadOnlyList<string> AlwaysOffered => [];
    }

    private static ToolDefinition Tool(string name) => new(name, $"{name}, for tests.", "{}", ToolEffect.Read, TimeSpan.FromSeconds(10));

    private static readonly Catalog Both = new(Tool("echo_tool"), Tool(SearchSetting.ToolName));

    [Fact]
    public void web_search_says_how_to_turn_it_on_until_it_is_set_up()
    {
        var rows = AdminToolsEndpoint.Get(Both, search: null);

        rows.Single(r => r.Name == SearchSetting.ToolName).Note
            .ShouldBe("Not set up yet: an admin can choose a search service on the Providers page.");
    }

    [Fact]
    public void web_search_says_nothing_once_it_is_set_up()
    {
        var rows = AdminToolsEndpoint.Get(Both, new SearchSetting { Id = Guid.NewGuid(), Kind = SearchSetting.Searxng, Url = "http://searxng:8080" });

        rows.Single(r => r.Name == SearchSetting.ToolName).Note.ShouldBeNull();
    }

    [Fact]
    public void no_other_tool_has_a_note()
    {
        AdminToolsEndpoint.Get(Both, search: null).Single(r => r.Name == "echo_tool").Note.ShouldBeNull();
    }

    [Fact]
    public async Task the_route_answers_an_admin_with_and_without_a_setting_and_sends_a_note_field()
    {
        var setup = await f.SetupOrgAsync();

        async Task<List<JsonElement>> ListAsync()
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Get.Url("/api/admin/tools"); });
            return JsonDocument.Parse(await r.ReadAsTextAsync()).RootElement.EnumerateArray().ToList();
        }

        var before = await ListAsync();
        var echo = before.Single(t => t.GetProperty("name").GetString() == "echo_tool");
        echo.GetProperty("note").ValueKind.ShouldBe(JsonValueKind.Null); // the field is there, and empty

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { kind = "searxng", url = "http://searxng:8080" }).ToUrl("/api/admin/search");
            s.StatusCodeShouldBe(204);
        });
        (await ListAsync()).ShouldAllBe(t => t.GetProperty("note").ValueKind == JsonValueKind.Null);
    }
}
