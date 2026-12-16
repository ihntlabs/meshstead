using System.Text.Json;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Marten;
using Meshstead.Plugins;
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
    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        f.Ha.Resolver.Answer("searxng", "172.18.0.5");
        f.Ha.Resolver.Answer("imagegen", "172.18.0.6");
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Catalog(params ToolDefinition[] tools) : IToolCatalog
    {
        public IReadOnlyList<ToolDefinition> All { get; } = tools;
        public IReadOnlyList<ToolDefinition> For(IEnumerable<string> names) => All.Where(t => names.Contains(t.Name)).ToList();
        public IReadOnlyList<string> AlwaysOffered => [];
    }

    private sealed class EmptyPlugins : IPluginCatalog
    {
        public IReadOnlyList<PluginInfo> All => [];
        public string? PluginOfTool(string toolName) => null;
        public string? PluginOfConnectionKind(string kindId) => null;
        public string? PluginOfOAuthApp(string oauthAppId) => null;
        public bool TryGet(string pluginId, out PluginInfo? info) { info = null; return false; }
    }

    private static ToolDefinition Tool(string name) => new(name, $"{name}, for tests.", "{}", ToolEffect.Read, TimeSpan.FromSeconds(10));

    private static readonly Catalog Both = new(Tool("echo_tool"), Tool(SearchSetting.ToolName));
    private static readonly EmptyPlugins NoPlugins = new();

    [Fact]
    public void web_search_says_how_to_turn_it_on_until_it_is_set_up()
    {
        var rows = AdminToolsEndpoint.Get(Both, NoPlugins, new AdminToolsData(null, null, null, []));

        rows.Single(r => r.Name == SearchSetting.ToolName).Note
            .ShouldBe("Not set up yet: an admin can choose a search service on the Providers page.");
    }

    [Fact]
    public void web_search_says_nothing_once_it_is_set_up()
    {
        var search = new SearchSetting { Id = Guid.NewGuid(), Kind = SearchSetting.Searxng, Url = "http://searxng:8080" };
        var rows = AdminToolsEndpoint.Get(Both, NoPlugins, new AdminToolsData(search, null, null, []));

        rows.Single(r => r.Name == SearchSetting.ToolName).Note.ShouldBeNull();
    }

    [Fact]
    public void no_other_tool_has_a_note()
    {
        AdminToolsEndpoint.Get(Both, NoPlugins, new AdminToolsData(null, null, null, []))
            .Single(r => r.Name == "echo_tool").Note.ShouldBeNull();
    }

    [Fact]
    public async Task the_note_is_the_callers_own_orgs_and_a_second_org_still_sees_it_after_the_first_sets_search_up()
    {
        var setup = await f.SetupOrgAsync();
        var (otherOrg, otherAdmin) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new Organization { Id = otherOrg, Name = "Other org" });
            session.Store(new Person { Id = otherAdmin, OrgId = otherOrg, Role = OrgRole.Admin, DisplayName = "Other admin" });
            await session.SaveChangesAsync();
        }

        async Task<List<JsonElement>> ListAsync(Guid person)
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/admin/tools"); });
            return JsonDocument.Parse(await r.ReadAsTextAsync()).RootElement.EnumerateArray().ToList();
        }
        static string? NoteOf(List<JsonElement> rows, string tool) =>
            rows.Single(t => t.GetProperty("name").GetString() == tool).GetProperty("note").GetString();

        // Before the org has a setting, web_search and generate_image say how to turn them on.
        NoteOf(await ListAsync(setup.PersonId), SearchSetting.ToolName).ShouldBe(AdminToolsEndpoint.SearchNotSetUp);
        NoteOf(await ListAsync(setup.PersonId), ImageGenSetting.ToolName).ShouldBe(AdminToolsEndpoint.ImageGenNotSetUp);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { kind = "searxng", url = "http://searxng:8080" }).ToUrl("/api/admin/search");
            s.StatusCodeShouldBe(204);
        });

        NoteOf(await ListAsync(setup.PersonId), SearchSetting.ToolName).ShouldBeNull();
        NoteOf(await ListAsync(setup.PersonId), ImageGenSetting.ToolName).ShouldBe(AdminToolsEndpoint.ImageGenNotSetUp);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { kind = "openai-custom", url = "http://imagegen:7860/v1" }).ToUrl("/api/admin/image-gen");
            s.StatusCodeShouldBe(204);
        });

        // Once this org has saved both settings, search/image-gen (and non-knowledge tools) have no note, and another org's admin still has both hints.
        var callerRows = await ListAsync(setup.PersonId);
        NoteOf(callerRows, SearchSetting.ToolName).ShouldBeNull();
        NoteOf(callerRows, ImageGenSetting.ToolName).ShouldBeNull();
        callerRows
            .Where(t => t.GetProperty("group").GetString() != "Knowledge")
            .ShouldAllBe(t => t.GetProperty("note").ValueKind == JsonValueKind.Null);
        NoteOf(await ListAsync(otherAdmin), SearchSetting.ToolName).ShouldBe(AdminToolsEndpoint.SearchNotSetUp);
        NoteOf(await ListAsync(otherAdmin), ImageGenSetting.ToolName).ShouldBe(AdminToolsEndpoint.ImageGenNotSetUp);
    }
}
