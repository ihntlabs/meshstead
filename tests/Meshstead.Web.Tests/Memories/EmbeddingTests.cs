using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Memories;

[Collection("meshstead")]
public class EmbeddingTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        f.Ha.Resolver.Answer("emb.test", "93.184.216.34");
    }
    public ValueTask DisposeAsync()
    {
        f.Provider.Reset();
        return ValueTask.CompletedTask;
    }

    private async Task AddOpenAiProviderAsync(Guid admin, string name = "emb", string baseUrl = "https://emb.test/v1")
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { kind = ProviderKinds.OpenAiCompatible, baseUrl, apiKey = "sk-test-embed-key-1234567890" })
                .ToUrl($"/api/admin/providers/{name}");
            s.StatusCodeShouldBe(204);
        });
    }

    private static string EmbeddingsJson(params float[][] vectors)
    {
        var data = vectors.Select((v, i) => new { @object = "embedding", index = i, embedding = v }).ToArray();
        return JsonSerializer.Serialize(new { @object = "list", data, model = "text-embedding-3-small", usage = new { prompt_tokens = 4, total_tokens = 4 } });
    }

    private OpenAiEmbedder CreateEmbedder(string provider = "emb", string model = "text-embedding-3-small", TimeProvider? clock = null) =>
        new(f.Host.Services.GetRequiredService<ProviderDirectory>(),
            new EmbeddingSettings { Provider = provider, Model = model },
            new HttpClient(f.Provider),
            clock ?? f.Clock);

    private static TurnContext PrivateTurn(Guid org, Guid room, Guid thread, Guid speaker) =>
        new(new OrgId(org), new RoomId(room), new ThreadId(thread), new PersonId(speaker),
            new HashSet<PersonId> { new(speaker) }, new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));

    [Fact]
    public async Task a_paraphrase_finds_the_memory_by_meaning()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        await AddOpenAiProviderAsync(fam.Jeff);
        var embedder = CreateEmbedder();

        var key = "emb/text-embedding-3-small/4";
        var msg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Facts");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Agent = "jules",
                Home = $"person:{fam.Jeff}",
                ThreadId = fam.PJThread,
                Text = "Ella starts college in August",
                Sources = [msg],
                Embedding = [1f, 0f, 0f, 0f],
                EmbeddingKey = key,
                At = f.Clock.GetUtcNow(),
            });
            for (var i = 0; i < 11; i++)
            {
                s.Insert(new LearnedMemory
                {
                    Id = Guid.NewGuid(),
                    OrgId = orgId,
                    Agent = "jules",
                    Home = $"person:{fam.Jeff}",
                    ThreadId = fam.PJThread,
                    Text = $"Unrelated routine fact {i} about gardening.",
                    Sources = [msg],
                    Embedding = [0f, 1f, 0f, 0f],
                    EmbeddingKey = key,
                    At = f.Clock.GetUtcNow().AddMinutes(i + 1),
                });
            }
            await s.SaveChangesAsync();
        }

        // Paraphrase query has no shared words with "Ella starts college in August", only near vector.
        f.Provider.Answer(HttpStatusCode.OK, EmbeddingsJson([0.96f, 0.04f, 0f, 0f]));
        var queryVec = (await embedder.EmbedAsync(["when does my kid leave for school"], CancellationToken.None)).ShouldNotBeNull();
        queryVec.Key.ShouldBe(key);

        await using var scope = f.Host.Services.CreateAsyncScope();
        var org = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(orgId), CancellationToken.None);
        var store = scope.ServiceProvider.GetRequiredService<LearnedStore>();
        var recalled = await store.RecallAsync(PrivateTurn(orgId, fam.PJ, fam.PJThread, fam.Jeff), org,
            "when does my kid leave for school", queryVec.Vectors[0], queryVec.Key, CancellationToken.None);

        recalled.Memories.ShouldNotBeEmpty();
        recalled.Memories[0].Text.ShouldBe("Ella starts college in August");
    }

    [Fact]
    public async Task a_hanging_or_wrong_sized_embedder_falls_back_to_words_within_3_seconds()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        await AddOpenAiProviderAsync(fam.Jeff);

        var msg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Deploy notes");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Agent = "jules",
                Home = $"person:{fam.Jeff}",
                ThreadId = fam.PJThread,
                Text = "We deploy on Tuesdays.",
                Sources = [msg],
                At = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        // Case 1: stub hangs forever and ignores CancellationToken -> returns null after 3 s of TestClock.
        var jumpClock = new TestClock(jumpTimers: true);
        var embedder = CreateEmbedder(clock: jumpClock);
        var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Provider.Handle((_, _) =>
        {
            requestSeen.TrySetResult();
            return new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        });

        var pending = embedder.EmbedAsync(["deploy"], CancellationToken.None);
        await requestSeen.Task;
        jumpClock.Advance(OpenAiEmbedder.Timeout + TimeSpan.FromMilliseconds(10));
        var timedOut = await pending;
        timedOut.ShouldBeNull();

        await using var scope = f.Host.Services.CreateAsyncScope();
        var org = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(orgId), CancellationToken.None);
        var store = scope.ServiceProvider.GetRequiredService<LearnedStore>();
        var wordFallback = await store.RecallAsync(PrivateTurn(orgId, fam.PJ, fam.PJThread, fam.Jeff), org,
            "deploy", timedOut?.Vectors[0], timedOut?.Key, CancellationToken.None);
        wordFallback.Memories.ShouldHaveSingleItem().Text.ShouldBe("We deploy on Tuesdays.");

        // Case 2: first call establishes 4 dims; subsequent 2-dim response is rejected -> null -> falls back to words.
        f.Provider.Answer(HttpStatusCode.OK, EmbeddingsJson([1f, 0f, 0f, 0f]));
        (await embedder.EmbedAsync(["warmup"], CancellationToken.None)).ShouldNotBeNull().Key.ShouldEndWith("/4");

        f.Provider.Answer(HttpStatusCode.OK, EmbeddingsJson([1f, 0f]));
        var wrongSized = await embedder.EmbedAsync(["deploy"], CancellationToken.None);
        wrongSized.ShouldBeNull();

        var afterWrongSized = await store.RecallAsync(PrivateTurn(orgId, fam.PJ, fam.PJThread, fam.Jeff), org,
            "deploy", wrongSized?.Vectors[0], wrongSized?.Key, CancellationToken.None);
        afterWrongSized.Memories.ShouldHaveSingleItem().Text.ShouldBe("We deploy on Tuesdays.");
    }

    [Fact]
    public async Task a_memory_embedded_by_another_model_is_found_by_words()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var msg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "Postgres note");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Agent = "jules",
                Home = $"person:{fam.Jeff}",
                ThreadId = fam.PJThread,
                Text = "The database runs Postgres 16.",
                Sources = [msg],
                Embedding = [1f, 0f],
                EmbeddingKey = "old-provider/old-model/2",
                At = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        await using var scope = f.Host.Services.CreateAsyncScope();
        var org = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(orgId), CancellationToken.None);
        var store = scope.ServiceProvider.GetRequiredService<LearnedStore>();

        // 4-dim query vector against 2-dim stored row: EmbeddingKey differs so pgvector <=> is never evaluated on mismatched dims.
        var recalled = await store.RecallAsync(PrivateTurn(orgId, fam.PJ, fam.PJThread, fam.Jeff), org,
            "postgres", [0f, 1f, 0f, 0f], "emb/new-model/4", CancellationToken.None);

        recalled.Memories.ShouldHaveSingleItem().Text.ShouldBe("The database runs Postgres 16.");
    }

    [Fact]
    public async Task batch_embeddings_align_by_response_index_and_reject_duplicate_or_out_of_range()
    {
        var fam = await f.FamilyAsync();
        await AddOpenAiProviderAsync(fam.Jeff);
        var embedder = CreateEmbedder();

        var outOfOrder = JsonSerializer.Serialize(new
        {
            @object = "list",
            data = new[]
            {
                new { @object = "embedding", index = 1, embedding = new[] { 0f, 1f, 0f, 0f } },
                new { @object = "embedding", index = 0, embedding = new[] { 1f, 0f, 0f, 0f } },
            },
            model = "text-embedding-3-small",
            usage = new { prompt_tokens = 4, total_tokens = 4 },
        });
        f.Provider.Answer(HttpStatusCode.OK, outOfOrder);
        var batch = (await embedder.EmbedAsync(["first", "second"], CancellationToken.None)).ShouldNotBeNull();
        batch.Vectors[0].ShouldBe([1f, 0f, 0f, 0f]);
        batch.Vectors[1].ShouldBe([0f, 1f, 0f, 0f]);

        var duplicateIdx = JsonSerializer.Serialize(new
        {
            @object = "list",
            data = new[]
            {
                new { @object = "embedding", index = 0, embedding = new[] { 1f, 0f, 0f, 0f } },
                new { @object = "embedding", index = 0, embedding = new[] { 0f, 1f, 0f, 0f } },
            },
            model = "text-embedding-3-small",
            usage = new { prompt_tokens = 4, total_tokens = 4 },
        });
        f.Provider.Answer(HttpStatusCode.OK, duplicateIdx);
        (await embedder.EmbedAsync(["a", "b"], CancellationToken.None)).ShouldBeNull();

        var outOfRangeIdx = JsonSerializer.Serialize(new
        {
            @object = "list",
            data = new[]
            {
                new { @object = "embedding", index = 0, embedding = new[] { 1f, 0f, 0f, 0f } },
                new { @object = "embedding", index = 5, embedding = new[] { 0f, 1f, 0f, 0f } },
            },
            model = "text-embedding-3-small",
            usage = new { prompt_tokens = 4, total_tokens = 4 },
        });
        f.Provider.Answer(HttpStatusCode.OK, outOfRangeIdx);
        (await embedder.EmbedAsync(["a", "b"], CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task query_scrubber_blocks_held_secrets_and_key_shapes()
    {
        var fam = await f.FamilyAsync();
        await AddOpenAiProviderAsync(fam.Jeff);
        var embedder = CreateEmbedder();
        var held = new TestSecrets { Held = ["held-db-password-999"] };

        var called = 0;
        f.Provider.Handle((_, _) =>
        {
            called++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(EmbeddingsJson([1f, 0f, 0f, 0f]), Encoding.UTF8, "application/json"),
            });
        });

        var blockedHeld = await MemoryQueryScrubber.EmbedQueryAsync("check held-db-password-999 please", embedder, [held], CancellationToken.None);
        blockedHeld.Vector.ShouldBeNull();

        var blockedKey = await MemoryQueryScrubber.EmbedQueryAsync("use sk-test-embed-key-1234567890", embedder, [held], CancellationToken.None);
        blockedKey.Vector.ShouldBeNull();

        called.ShouldBe(0);
    }

    [Fact]
    public void vector_extension_is_not_registered_when_embeddings_are_unconfigured()
    {
        var opts = (Marten.StoreOptions)f.Host.DocumentStore().Options;
        opts.Storage.ExtendedSchemaObjects.OfType<Weasel.Postgresql.Extension>()
            .Any(e => e.ExtensionName == "vector")
            .ShouldBeFalse();
    }
}
