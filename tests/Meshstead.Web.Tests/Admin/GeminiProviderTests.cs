using System.Net;
using System.Text;
using Marten;
using Meshstead.Memories;
using Meshstead.Providers;
using Meshstead.Providers.Gemini;
using Meshstead.Web.Admin;
using Shouldly;

namespace Meshstead.Web.Tests.Admin;

[Collection("meshstead")]
public class GeminiProviderTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task put_provider_supports_gemini_with_explicit_and_default_base_url()
    {
        var setup = await f.SetupOrgAsync("Admin", "Gemini Org");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutProvider(ProviderKinds.Gemini, "https://generativelanguage.googleapis.com", "AIzaSy-secret-key-1234", Create: true))
                .ToUrl("/api/admin/providers/gemini");
            s.StatusCodeShouldBe(204);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutProvider(ProviderKinds.Gemini, null, "AIzaSy-secret-key-5678", Create: true))
                .ToUrl("/api/admin/providers/gemini-default");
            s.StatusCodeShouldBe(204);
        });

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();
        var explicitRow = await session.LoadAsync<StoredProvider>("gemini");
        explicitRow.ShouldNotBeNull();
        explicitRow.Kind.ShouldBe(ProviderKinds.Gemini);
        explicitRow.BaseUrl.ShouldBe(GeminiEndpoint.DefaultBaseUrl);

        var defaultRow = await session.LoadAsync<StoredProvider>("gemini-default");
        defaultRow.ShouldNotBeNull();
        defaultRow.Kind.ShouldBe(ProviderKinds.Gemini);
        defaultRow.BaseUrl.ShouldBe(GeminiEndpoint.DefaultBaseUrl);
    }

    [Fact]
    public async Task test_provider_supports_gemini_kind()
    {
        var setup = await f.SetupOrgAsync("Admin", "Gemini Test Org");

        f.Provider.Handle((req, _) =>
        {
            if (req.RequestUri?.AbsolutePath.EndsWith("/models", StringComparison.Ordinal) == true)
            {
                const string json = """
                    {
                      "models": [
                        { "name": "models/gemini-2.5-pro", "supportedGenerationMethods": ["generateContent"] },
                        { "name": "models/gemini-4-hydrogen", "supportedGenerationMethods": ["generateContent"] }
                      ]
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new TestProviderRequest(null, ProviderKinds.Gemini, null, "AIzaSy-test-key-0123456789"))
                .ToUrl("/api/admin/providers/test");
            s.StatusCodeShouldBe(200);
        });

        var result = await res.ReadAsJsonAsync<ProviderTestResult>();
        result.ShouldNotBeNull();
        result.Ok.ShouldBeTrue();
        result.ModelCount.ShouldBe(2);
    }

    [Fact]
    public async Task startup_upgrade_migrates_legacy_gemini_providers_idempotently_and_skips_embeddings_refs()
    {
        var orgId = Guid.NewGuid();
        var skippedOrgId = Guid.NewGuid();

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new StoredProvider
            {
                Id = "gemini",
                OrgId = orgId,
                Kind = ProviderKinds.OpenAiCompatible,
                BaseUrl = GeminiProviderUpgrade.LegacyOpenAiUrl,
                ProtectedKey = "enc",
                KeyLast4 = "1234",
            });
            session.Store(new StoredProvider
            {
                Id = "gemini-emb",
                OrgId = skippedOrgId,
                Kind = ProviderKinds.OpenAiCompatible,
                BaseUrl = GeminiProviderUpgrade.LegacyOpenAiUrl + "/",
                ProtectedKey = "enc",
                KeyLast4 = "5678",
            });
            session.Store(new EmbeddingConfig
            {
                OrgId = skippedOrgId,
                Disabled = false,
                Provider = "gemini-emb",
                Model = "text-embedding-004",
            });
            await session.SaveChangesAsync();
        }

        var first = await GeminiProviderUpgrade.RunAsync(store, TimeProvider.System, CancellationToken.None);
        first.ShouldBe(1);

        var second = await GeminiProviderUpgrade.RunAsync(store, TimeProvider.System, CancellationToken.None);
        second.ShouldBe(0);

        await using var query = store.QuerySession();
        var upgraded = await query.LoadAsync<StoredProvider>("gemini");
        upgraded.ShouldNotBeNull();
        upgraded.Kind.ShouldBe(ProviderKinds.Gemini);
        upgraded.BaseUrl.ShouldBe(GeminiEndpoint.DefaultBaseUrl);

        var skipped = await query.LoadAsync<StoredProvider>("gemini-emb");
        skipped.ShouldNotBeNull();
        skipped.Kind.ShouldBe(ProviderKinds.OpenAiCompatible);
    }
}
