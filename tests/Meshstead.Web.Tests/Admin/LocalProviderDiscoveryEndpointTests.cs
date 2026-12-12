using Meshstead.Providers;
using Shouldly;

namespace Meshstead.Web.Tests.Admin;

[Collection("meshstead")]
public class LocalProviderDiscoveryEndpointTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task discover_local_enforces_admin_policy_and_ssrf_guard()
    {
        var fam = await f.FamilyAsync();

        // Member is forbidden (403).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { }).ToUrl("/api/admin/providers/discover-local");
            s.StatusCodeShouldBe(403);
        });

        // Cloud metadata URL rejected (400).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { customBaseUrl = "http://169.254.169.254/latest/meta-data" }).ToUrl("/api/admin/providers/discover-local");
            s.StatusCodeShouldBe(400);
        });

        // Public host rejected (400).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { customBaseUrl = "https://api.openai.com/v1" }).ToUrl("/api/admin/providers/discover-local");
            s.StatusCodeShouldBe(400);
        });

        // Admin default discovery returns 200 with a valid response list.
        var okRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl("/api/admin/providers/discover-local");
            s.StatusCodeShouldBe(200);
        });
        var body = await okRes.ReadAsJsonAsync<LocalProviderDiscoveryResponse>();
        body.ShouldNotBeNull();
        body!.Runtimes.ShouldNotBeNull();
    }

    [Fact]
    public async Task put_provider_allows_keyless_local_provider_but_requires_key_for_public_and_metadata_urls()
    {
        var fam = await f.FamilyAsync();

        // Keyless local Ollama provider saves cleanly (204).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = ProviderKinds.OpenAiCompatible,
                baseUrl = "http://localhost:11434/v1",
                apiKey = (string?)null,
                create = true,
            }).ToUrl("/api/admin/providers/ollama");
            s.StatusCodeShouldBe(204);
        });

        // Keyless public provider still rejected (400).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = ProviderKinds.OpenAiCompatible,
                baseUrl = "https://api.openai.com/v1",
                apiKey = (string?)null,
                create = true,
            }).ToUrl("/api/admin/providers/openai-nokey");
            s.StatusCodeShouldBe(400);
        });

        // Keyless cloud metadata URL rejected (400).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = ProviderKinds.OpenAiCompatible,
                baseUrl = "http://169.254.169.254/v1",
                apiKey = (string?)null,
                create = true,
            }).ToUrl("/api/admin/providers/meta-nokey");
            s.StatusCodeShouldBe(400);
        });
    }
}
