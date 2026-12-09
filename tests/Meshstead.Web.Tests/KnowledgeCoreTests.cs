using System.Text.Json;
using Meshstead.Agent.Knowledge;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class KnowledgeCoreTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static TurnContext TurnFor(Guid orgId, Guid roomId, Guid threadId, Guid speakerId, string agentId, params Guid[] audience) =>
        new(new OrgId(orgId), new RoomId(roomId), new ThreadId(threadId), new PersonId(speakerId),
            audience.Select(a => new PersonId(a)).ToHashSet(), new AgentId(agentId), null, [], new TurnId(Guid.NewGuid()));

    [Fact]
    public async Task visibility_enforces_org_group_and_personal_scopes_fail_closed()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        var groupId = Guid.NewGuid();
        var bob = (await f.AddPersonAsync(fam.Jeff, "Bob")).PersonId;

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new OrgGroup
            {
                Id = groupId,
                OrgId = orgId,
                Name = "Engineering",
                Slug = "engineering",
                Members = [fam.Amanda, bob],
                Managers = [bob],
                CreatedAt = f.Clock.GetUtcNow(),
                UpdatedAt = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        await using var scope = f.Host.Services.CreateAsyncScope();
        var org = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(orgId), CancellationToken.None);

        var orgCol = new KnowledgeCollection { Id = Guid.NewGuid(), OrgId = orgId, Slug = "company", Name = "Company", ScopeKind = KnowledgeScopeKind.Org };
        var grpCol = new KnowledgeCollection { Id = Guid.NewGuid(), OrgId = orgId, Slug = "eng", Name = "Eng", ScopeKind = KnowledgeScopeKind.Group, GroupIds = [groupId] };
        var amandaPersonal = new KnowledgeCollection { Id = Guid.NewGuid(), OrgId = orgId, Slug = "amanda-notes", Name = "Amanda Notes", ScopeKind = KnowledgeScopeKind.Personal, OwnerPersonId = fam.Amanda };

        // Org Admin (Jeff) can read Org and Group, but NOT Amanda's Personal collection.
        KnowledgeStore.CanReadCollection(orgCol, new PersonId(fam.Jeff), org).ShouldBeTrue();
        KnowledgeStore.CanReadCollection(grpCol, new PersonId(fam.Jeff), org).ShouldBeTrue();
        KnowledgeStore.CanReadCollection(amandaPersonal, new PersonId(fam.Jeff), org).ShouldBeFalse();

        // Group member (Amanda) can read Org, Group, and own Personal; cannot manage Group.
        KnowledgeStore.CanReadCollection(grpCol, new PersonId(fam.Amanda), org).ShouldBeTrue();
        KnowledgeStore.CanReadCollection(amandaPersonal, new PersonId(fam.Amanda), org).ShouldBeTrue();
        KnowledgeStore.CanManageCollection(grpCol, new PersonId(fam.Amanda), org).ShouldBeFalse();

        // Group manager (Bob) can manage Group.
        KnowledgeStore.CanManageCollection(grpCol, new PersonId(bob), org).ShouldBeTrue();

        // Shared room with Amanda + Jeff: Amanda's Personal is NOT usable (Jeff cannot read it).
        var sharedTurn = TurnFor(orgId, fam.G, fam.GThread, fam.Amanda, "jules", fam.Amanda, fam.Jeff);
        KnowledgeStore.UsableInTurn(orgCol, sharedTurn, org).ShouldBeTrue();
        KnowledgeStore.UsableInTurn(grpCol, sharedTurn, org).ShouldBeTrue();
        KnowledgeStore.UsableInTurn(amandaPersonal, sharedTurn, org).ShouldBeFalse();

        // Private chat with Amanda only: Amanda's Personal IS usable.
        var privateTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Amanda, "jules", fam.Amanda);
        KnowledgeStore.UsableInTurn(amandaPersonal, privateTurn, org).ShouldBeTrue();
    }

    [Fact]
    public async Task hybrid_search_and_embedding_handler_respect_model_guard_and_tags()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var colId = Guid.NewGuid();
        var doc1Id = Guid.NewGuid();
        var doc2Id = Guid.NewGuid();
        var content1 = "# Runbook\nRestarting the PostgreSQL primary requires draining connections first.";
        var hash1 = KnowledgeDocument.ComputeContentHash(content1);

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var store = new KnowledgeStore(s);
            KnowledgeStore.StoreCollection(s, new KnowledgeCollection
            {
                Id = colId,
                OrgId = orgId,
                Slug = "ops-kb",
                Name = "Ops KB",
                ScopeKind = KnowledgeScopeKind.Org,
                CreatedBy = fam.Jeff,
                CreatedAt = f.Clock.GetUtcNow(),
                UpdatedAt = f.Clock.GetUtcNow(),
            });

            await store.UpsertDocumentAsync(s, new KnowledgeDocument
            {
                Id = doc1Id,
                OrgId = orgId,
                CollectionId = colId,
                Path = "runbooks/postgres.md",
                Title = "Postgres Runbook",
                Content = content1,
                ContentHash = hash1,
                Tags = ["postgres", "ops"],
                ByteCount = content1.Length,
                UpdatedBy = fam.Jeff,
            }, KnowledgeChunker.Chunk(content1), f.Clock.GetUtcNow(), CancellationToken.None);

            var content2 = "# Gardening\nWater tomatoes every morning in summer.";
            await store.UpsertDocumentAsync(s, new KnowledgeDocument
            {
                Id = doc2Id,
                OrgId = orgId,
                CollectionId = colId,
                Path = "personal/garden.md",
                Title = "Garden Notes",
                Content = content2,
                ContentHash = KnowledgeDocument.ComputeContentHash(content2),
                Tags = ["garden"],
                ByteCount = content2.Length,
                UpdatedBy = fam.Jeff,
            }, KnowledgeChunker.Chunk(content2), f.Clock.GetUtcNow(), CancellationToken.None);

            await s.SaveChangesAsync();
        }

        // Embed doc1 using a fake embedder
        var key = "fake/embed/4";
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var store = new KnowledgeStore(s);
            var msg = new EmbedKnowledgeDocument(orgId, colId, doc1Id, hash1);
            var plan = await EmbedKnowledgeDocumentHandler.LoadAsync(
                msg, store, new FakeEmbedder(key, [1f, 0f, 0f, 0f]), CancellationToken.None);
            await EmbedKnowledgeDocumentHandler.HandleAsync(msg, plan, s, store, CancellationToken.None);
            await s.SaveChangesAsync();
        }

        await using var scope = f.Host.Services.CreateAsyncScope();
        var readStore = scope.ServiceProvider.GetRequiredService<KnowledgeStore>();

        // FTS-only search
        var ftsHits = await readStore.SearchAsync(new OrgId(orgId), [colId], "PostgreSQL draining", null, null, CancellationToken.None);
        ftsHits.Count.ShouldBe(1);
        ftsHits[0].DocumentPath.ShouldBe("runbooks/postgres.md");

        // Vector-only paraphrase with matching key
        var vecHits = await readStore.SearchAsync(new OrgId(orgId), [colId], "unrelatedquerytoken", [0.99f, 0.01f, 0f, 0f], key, CancellationToken.None);
        vecHits.Count.ShouldBe(1);
        vecHits[0].DocumentId.ShouldBe(doc1Id);

        // Model-guarded: mismatched EmbeddingKey must NOT match vector
        var wrongKeyHits = await readStore.SearchAsync(new OrgId(orgId), [colId], "unrelatedquerytoken", [0.99f, 0.01f, 0f, 0f], "other/model/4", CancellationToken.None);
        wrongKeyHits.ShouldBeEmpty();

        // Tag filter
        var tagHits = await readStore.SearchAsync(new OrgId(orgId), [colId], "", null, null, CancellationToken.None, tag: "garden");
        tagHits.Count.ShouldBe(1);
        tagHits[0].DocumentPath.ShouldBe("personal/garden.md");
    }

    [Fact]
    public async Task read_tools_and_prompt_injection_enforce_visibility_and_slicing()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var orgColId = Guid.NewGuid();
        var patColId = Guid.NewGuid();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var store = new KnowledgeStore(s);
            KnowledgeStore.StoreCollection(s, new KnowledgeCollection
            {
                Id = orgColId,
                OrgId = orgId,
                Slug = "handbook",
                Name = "Employee Handbook",
                Description = "Company policies",
                ScopeKind = KnowledgeScopeKind.Org,
                CreatedBy = fam.Jeff,
                CreatedAt = f.Clock.GetUtcNow(),
                UpdatedAt = f.Clock.GetUtcNow(),
            });
            KnowledgeStore.StoreCollection(s, new KnowledgeCollection
            {
                Id = patColId,
                OrgId = orgId,
                Slug = "pat-secret",
                Name = "Pat Secret",
                ScopeKind = KnowledgeScopeKind.Personal,
                OwnerPersonId = fam.Amanda,
                CreatedBy = fam.Amanda,
                CreatedAt = f.Clock.GetUtcNow(),
                UpdatedAt = f.Clock.GetUtcNow(),
            });

            var body = "Welcome to the company handbook.\n" + new string('x', 50);
            await store.UpsertDocumentAsync(s, new KnowledgeDocument
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                CollectionId = orgColId,
                Path = "onboarding/welcome.md",
                Title = "Welcome",
                Content = body,
                ContentHash = KnowledgeDocument.ComputeContentHash(body),
                Tags = ["onboarding"],
                ByteCount = body.Length,
                UpdatedBy = fam.Jeff,
            }, KnowledgeChunker.Chunk(body), f.Clock.GetUtcNow(), CancellationToken.None);

            await s.SaveChangesAsync();
        }

        await using var scope = f.Host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var tools = sp.GetServices<ITool>().ToDictionary(t => t.Definition.Name);
        var sharedTurn = TurnFor(orgId, fam.G, fam.GThread, fam.Amanda, "jules", fam.Amanda, fam.Jeff);

        // knowledge_list in shared room shows handbook, hides pat-secret
        var listRes = await tools[KnowledgeTools.List].InvokeAsync(new ToolCall("1", KnowledgeTools.List, "{}"), sharedTurn, sp, CancellationToken.None);
        listRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        listRes.Content.ShouldContain("handbook");
        listRes.Content.ShouldNotContain("pat-secret");

        // knowledge_read refuses pat-secret in shared room
        var deniedRead = await tools[KnowledgeTools.Read].InvokeAsync(
            new ToolCall("2", KnowledgeTools.Read, JsonSerializer.Serialize(new { collection = "pat-secret", path = "a.md" })),
            sharedTurn, sp, CancellationToken.None);
        deniedRead.Outcome.ShouldBe(ToolOutcome.Failed);

        // knowledge_read reads handbook with slicing
        var okRead = await tools[KnowledgeTools.Read].InvokeAsync(
            new ToolCall("3", KnowledgeTools.Read, JsonSerializer.Serialize(new { collection = "handbook", path = "onboarding/welcome.md", offset = 0, limit = 20 })),
            sharedTurn, sp, CancellationToken.None);
        okRead.Outcome.ShouldBe(ToolOutcome.Succeeded);
        okRead.Content.ShouldContain("Welcome to the compa");
        okRead.Content.ShouldContain("Truncated:");

        // knowledge_search finds handbook doc
        var searchRes = await tools[KnowledgeTools.Search].InvokeAsync(
            new ToolCall("4", KnowledgeTools.Search, JsonSerializer.Serialize(new { query = "handbook" })),
            sharedTurn, sp, CancellationToken.None);
        searchRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        searchRes.Content.ShouldContain("onboarding/welcome.md");

        // Prompt injection: included when agent has knowledge read tool and >=1 usable collection
        var agentWithKn = new AgentDefinition { Id = "jules", DisplayName = "Jules", Tools = [KnowledgeTools.Search] };
        var promptWith = PromptBuilder.Build(sharedTurn, agentWithKn, new Dictionary<PersonId, string>(), [],
            toolsOffered: true, knowledgeCollections: [new KnowledgeCollection { Slug = "handbook", Name = "Handbook", DocumentCount = 1 }]);
        promptWith[0].Text.ShouldContain("## Knowledge Collections");
        promptWith[0].Text.ShouldContain("handbook");

        var agentWithoutKn = new AgentDefinition { Id = "jules", DisplayName = "Jules", Tools = [] };
        var promptWithout = PromptBuilder.Build(sharedTurn, agentWithoutKn, new Dictionary<PersonId, string>(), [],
            toolsOffered: true, knowledgeCollections: [new KnowledgeCollection { Slug = "handbook", Name = "Handbook", DocumentCount = 1 }]);
        promptWithout[0].Text.ShouldNotContain("## Knowledge Collections");
    }

    private sealed class FakeEmbedder(string key, float[] vector) : IEmbedder
    {
        public Task<EmbeddingBatch?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
            Task.FromResult<EmbeddingBatch?>(new EmbeddingBatch(key, texts.Select(_ => vector).ToArray()));
    }
}
