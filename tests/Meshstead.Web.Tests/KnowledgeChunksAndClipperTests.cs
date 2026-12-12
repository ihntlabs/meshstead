using Marten;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Web.Knowledge;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class KnowledgeChunksAndClipperTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task document_chunks_report_embedded_stale_missing_and_reembed_cascades()
    {
        var fam = await f.FamilyAsync(); // Jeff = Admin, Amanda = Member
        var orgId = await f.OrgOfAsync(fam.Jeff);

        // Create Org collection as admin
        var col = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Handbook", scopeKind = "Org" }).ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(201);
        })).ReadAsJson<KnowledgeCollectionView>()!;

        // Upsert a multi-section document producing 3 chunks
        var body = string.Join("\n\n", [
            "# Section One\n\n" + new string('A', 600),
            "## Section Two\n\n" + new string('B', 600),
            "## Section Three\n\n" + new string('C', 600),
        ]);
        var doc = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { path = "guides/ops.md", content = body }).ToUrl($"/api/knowledge/collections/{col.Id}/documents");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<KnowledgeDocumentDetailView>()!;

        // Configure active org embeddings and seed mixed chunk states: embedded, stale, missing.
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new EmbeddingConfig
            {
                OrgId = orgId,
                Disabled = false,
                Provider = "ollama",
                Model = "nomic-embed-text",
                UpdatedAt = f.Clock.GetUtcNow(),
                UpdatedBy = fam.Jeff,
            });

            var chunks = (await s.Query<KnowledgeChunk>()
                .Where(c => c.OrgId == orgId && c.DocumentId == doc.Id)
                .OrderBy(c => c.ChunkIndex)
                .ToListAsync()).ToList();

            chunks.Count.ShouldBeGreaterThanOrEqualTo(3);
            chunks[0].Embedding = [0.5f, 0.5f, 0.5f];
            chunks[0].EmbeddingKey = "ollama/nomic-embed-text/3";
            chunks[1].Embedding = [0.2f, 0.8f];
            chunks[1].EmbeddingKey = "openai/text-embedding-3-small/2";
            chunks[2].Embedding = null;
            chunks[2].EmbeddingKey = null;

            s.Store(chunks[0]);
            s.Store(chunks[1]);
            s.Store(chunks[2]);
            await s.SaveChangesAsync();
        }
        f.Host.Services.GetRequiredService<IEmbeddingCacheInvalidator>().InvalidateCache();

        // Amanda (reader) can inspect chunks & embedding status.
        var chunksView = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/knowledge/collections/{col.Id}/documents/chunks?path=guides/ops.md");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<KnowledgeDocumentChunksView>()!;

        chunksView.DocumentId.ShouldBe(doc.Id);
        chunksView.Path.ShouldBe("guides/ops.md");
        chunksView.EmbeddingsConfigured.ShouldBeTrue();
        chunksView.ActiveEmbeddingKey.ShouldBe("ollama/nomic-embed-text/3");
        chunksView.TotalChunks.ShouldBe(chunksView.Chunks.Count);
        chunksView.EmbeddedChunks.ShouldBe(1);
        chunksView.StaleChunks.ShouldBe(1);
        chunksView.Chunks[0].Status.ShouldBe("embedded");
        chunksView.Chunks[0].Dimensions.ShouldBe(3);
        chunksView.Chunks[1].Status.ShouldBe("stale");
        chunksView.Chunks[1].Dimensions.ShouldBe(2);
        chunksView.Chunks[2].Status.ShouldBe("missing");
        chunksView.Chunks[2].Dimensions.ShouldBe(0);

        // Amanda cannot re-embed Org collection document -> 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/knowledge/collections/{col.Id}/documents/reembed?path=guides/ops.md");
            s.StatusCodeShouldBe(403);
        });

        // Jeff (admin/manager) re-embeds the single document -> cascades EmbedKnowledgeDocument
        var tracked = await f.Host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .Timeout(TimeSpan.FromSeconds(15))
            .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                var res = await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Url($"/api/knowledge/collections/{col.Id}/documents/reembed?path=guides/ops.md");
                    s.StatusCodeShouldBe(200);
                });
                res.ReadAsJson<KnowledgeReembedResponse>()!.Queued.ShouldBe(1);
            }));

        var msg = tracked.Sent.MessagesOf<EmbedKnowledgeDocument>().ShouldHaveSingleItem();
        msg.CollectionId.ShouldBe(col.Id);
        msg.DocumentId.ShouldBe(doc.Id);
        msg.ContentHash.ShouldBe(doc.ContentHash);
    }

    [Fact]
    public async Task clip_url_enforces_ssrf_secret_guards_and_ingests_markdown_with_embed_cascade()
    {
        var fam = await f.FamilyAsync(); // Jeff = Admin, Amanda = Member
        var col = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Web Clips", scopeKind = "Org" }).ToUrl("/api/knowledge/collections");
            s.StatusCodeShouldBe(201);
        })).ReadAsJson<KnowledgeCollectionView>()!;

        // Member cannot clip into Org collection -> 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { url = "https://example.com/article" }).ToUrl($"/api/knowledge/collections/{col.Id}/clip-url");
            s.StatusCodeShouldBe(403);
        });

        // SSRF refusal: loopback & private/metadata IPs -> 400, zero network dials.
        f.WebFetch.Resolver.Answer("local.test", "127.0.0.1");
        f.WebFetch.Resolver.Answer("meta.test", "169.254.169.254");
        foreach (var badUrl in new[] { "http://127.0.0.1/secret", "http://local.test/admin", "http://meta.test/latest/meta-data/" })
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { url = badUrl }).ToUrl($"/api/knowledge/collections/{col.Id}/clip-url");
                s.StatusCodeShouldBe(400);
            });
        }
        f.WebFetch.Dialled.ShouldBeEmpty();

        // Secret-in-URL refusal -> 400, zero network dials.
        f.WebFetch.Resolver.Answer("docs.example.com", "93.184.216.34");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { url = "http://docs.example.com/page?token=sk-proj-1234567890abcdefghijklmnop" })
                .ToUrl($"/api/knowledge/collections/{col.Id}/clip-url");
            s.StatusCodeShouldBe(400);
        });
        f.WebFetch.Dialled.ShouldBeEmpty();

        // Public HTML page -> clips cleanly into clips/{slug}.md with YAML frontmatter and cascades EmbedKnowledgeDocument.
        f.WebFetch.Web.Page(
            "docs.example.com",
            "/meshstead-guide",
            "text/html; charset=utf-8",
            "<html><head><title>Meshstead Guide</title></head><body><h1>Meshstead Guide</h1><p>Self-hosted agents with durable workflows.</p><a href=\"/next\">Next</a></body></html>");

        KnowledgeDocumentDetailView? clipped = null;
        var tracked = await f.Host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .Timeout(TimeSpan.FromSeconds(15))
            .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                var res = await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Json(new
                    {
                        url = "http://docs.example.com/meshstead-guide",
                        tags = new[] { "docs", "#reference" },
                    }).ToUrl($"/api/knowledge/collections/{col.Id}/clip-url");
                    s.StatusCodeShouldBe(200);
                });
                clipped = res.ReadAsJson<KnowledgeDocumentDetailView>()!;
            }));

        clipped.ShouldNotBeNull();
        clipped.Title.ShouldBe("Meshstead Guide");
        clipped.Path.ShouldBe("clips/meshstead-guide.md");
        clipped.SourceUrl.ShouldBe("http://docs.example.com/meshstead-guide");
        clipped.Tags.ShouldBe(["docs", "reference"]);
        clipped.Content.ShouldContain("source_url: \"http://docs.example.com/meshstead-guide\"");
        clipped.Content.ShouldContain("Self-hosted agents with durable workflows.");
        clipped.Content.ShouldContain("http://docs.example.com/next");

        var embedMsg = tracked.Sent.MessagesOf<EmbedKnowledgeDocument>().ShouldHaveSingleItem();
        embedMsg.DocumentId.ShouldBe(clipped.Id);
    }
}
