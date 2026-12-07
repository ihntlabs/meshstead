using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Knowledge;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public sealed class KnowledgeProductPolishTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static TurnContext TurnFor(Guid orgId, Guid roomId, Guid threadId, Guid speakerId, string agentId, params Guid[] audience) =>
        new(
            new OrgId(orgId),
            new RoomId(roomId),
            new ThreadId(threadId),
            new PersonId(speakerId),
            audience.Select(a => new PersonId(a)).ToHashSet(),
            new AgentId(agentId),
            null,
            [],
            new TurnId(Guid.NewGuid()));

    [Fact]
    public async Task attached_collections_auto_offer_knowledge_prompt_and_emit_visible_citations()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        var colId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new KnowledgeCollection
            {
                Id = colId,
                OrgId = orgId,
                Slug = "scouting-america",
                Name = "Scouting America",
                Description = "Advancement requirements",
                ScopeKind = KnowledgeScopeKind.Org,
                CreatedBy = fam.Jeff,
                CreatedAt = f.Clock.GetUtcNow(),
                UpdatedAt = f.Clock.GetUtcNow(),
            });
            var content = "# Eagle Scout\n\n## Requirement 3\nEarn 21 merit badges including Eagle-required badges.";
            await new KnowledgeStore(s).UpsertDocumentAsync(s, new KnowledgeDocument
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                CollectionId = colId,
                Path = "ranks/eagle.md",
                Title = "Eagle Scout",
                ContentType = "text/markdown",
                Content = content,
                ContentHash = "hash-eagle",
                ByteCount = content.Length,
                UpdatedAt = f.Clock.GetUtcNow(),
                UpdatedBy = fam.Jeff,
            }, KnowledgeChunker.Chunk(content), f.Clock.GetUtcNow(), CancellationToken.None);

            s.Store(new AgentDefinition
            {
                Id = "scout",
                OrgId = orgId,
                DisplayName = "Scout",
                Provider = "openai",
                Model = "gpt-5",
                Tools = [],
                KnowledgeCollectionIds = [colId],
            });
            await s.SaveChangesAsync();
        }

        // PromptBuilder emits Knowledge block when agent has attached collections even with Tools = []
        var turnCtx = TurnFor(orgId, fam.G, fam.GThread, fam.Jeff, "scout", fam.Jeff, fam.Amanda);
        var scoutAgent = new AgentDefinition { Id = "scout", DisplayName = "Scout", Tools = [], KnowledgeCollectionIds = [colId] };
        var prompt = PromptBuilder.Build(turnCtx, scoutAgent, new Dictionary<PersonId, string>(), [],
            toolsOffered: true, knowledgeCollections: [new KnowledgeCollection { Id = colId, Slug = "scouting-america", Name = "Scouting America", DocumentCount = 1 }]);
        prompt[0].Text.ShouldContain("## Knowledge Collections");
        prompt[0].Text.ShouldContain("scouting-america");

        // AdminTools includes helpful note for knowledge read tools
        var adminToolsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
            s.StatusCodeShouldBe(200);
        });
        var adminTools = adminToolsRes.ReadAsJson<JsonElement[]>();
        var searchListing = adminTools.Single(t => t.GetProperty("name").GetString() == KnowledgeTools.Search);
        searchListing.GetProperty("note").GetString()!.ShouldContain("Automatically enabled");

        // knowledge_search emits KnowledgeCitationOutput -> ToolOutputChecks -> TurnPartKinds.KnowledgeCitation
        await using var scope = f.Host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var tools = sp.GetServices<ITool>().ToDictionary(t => t.Definition.Name);
        var call = new ToolCall("call-1", KnowledgeTools.Search, JsonSerializer.Serialize(new { query = "merit badges" }));
        var searchResult = await tools[KnowledgeTools.Search].InvokeAsync(call, turnCtx, sp, CancellationToken.None);
        searchResult.Outcome.ShouldBe(ToolOutcome.Succeeded);
        searchResult.Outputs.Count.ShouldBeGreaterThan(0);

        var checkedParts = await ToolOutputChecks.CheckAsync(
            searchResult.Outputs,
            new ExecuteTool(fam.GThread, turnCtx.Turn.Value, 1, call, TurnContextWire.From(turnCtx), f.Clock.GetUtcNow(), false),
            tools[KnowledgeTools.Search].Definition,
            sp,
            CancellationToken.None);
        checkedParts.Parts.Count.ShouldBe(1);
        checkedParts.Parts[0].Kind.ShouldBe(TurnPartKinds.KnowledgeCitation);

        // Store citation part on thread stream: visible to Jeff & Amanda, hidden from Amanda when scope is Jeff's private scope
        var visibleScope = Scope.Room(new RoomId(fam.G)).ToString();
        var privateScope = Scope.Person(new PersonId(fam.Jeff)).ToString();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(fam.GThread,
                new TurnPartAdded(turnCtx.Turn.Value, 1, "kc-1", TurnPartKinds.KnowledgeCitation, TurnPartKinds.KnowledgeCitationVersion,
                    "call-1", checkedParts.Parts[0].Summary, checkedParts.Parts[0].DataJson, visibleScope, f.Clock.GetUtcNow()),
                new TurnPartAdded(turnCtx.Turn.Value, 2, "kc-2", TurnPartKinds.KnowledgeCitation, TurnPartKinds.KnowledgeCitationVersion,
                    "call-2", checkedParts.Parts[0].Summary, checkedParts.Parts[0].DataJson, privateScope, f.Clock.GetUtcNow()));
            await s.SaveChangesAsync();
        }

        var amandaRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/citations");
            s.StatusCodeShouldBe(200);
        });
        var amandaCitations = amandaRes.ReadAsJson<JsonElement[]>();
        amandaCitations.Length.ShouldBe(1);
        amandaCitations[0].GetProperty("part").GetProperty("kind").GetString().ShouldBe(TurnPartKinds.KnowledgeCitation);
        amandaCitations[0].GetProperty("part").GetProperty("data").GetProperty("collectionSlug").GetString().ShouldBe("scouting-america");

        var jeffRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/citations");
            s.StatusCodeShouldBe(200);
        });
        var jeffCitations = jeffRes.ReadAsJson<JsonElement[]>();
        jeffCitations.Length.ShouldBe(2);

        // Capabilities endpoint defaults to directorySyncEnabled: false, and returns true when AllowedSourceRoots is configured
        var capsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/knowledge/capabilities");
            s.StatusCodeShouldBe(200);
        });
        capsRes.ReadAsJson<JsonElement>().GetProperty("directorySyncEnabled").GetBoolean().ShouldBeFalse();

        var enabledCaps = await KnowledgeCapabilitiesEndpoint.Get(
            new Person { Id = fam.Amanda, OrgId = orgId },
            Options.Create(new KnowledgeSyncOptions { AllowedSourceRoots = ["/tmp/vaults"] }),
            embedder: null,
            CancellationToken.None);
        enabledCaps.DirectorySyncEnabled.ShouldBeTrue();
    }
}
