using Meshstead.Providers;

namespace Meshstead.Core.Tests.Providers;

public class OllamaEndpointUrlTests
{
    [Theory]
    [InlineData("http://localhost:11434", "http://localhost:11434/", "http://localhost:11434/api/tags")]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/", "http://localhost:11434/api/tags")]
    [InlineData("http://localhost:11434/v1/", "http://localhost:11434/", "http://localhost:11434/api/tags")]
    [InlineData("http://localhost:11434/api", "http://localhost:11434/", "http://localhost:11434/api/tags")]
    [InlineData("http://localhost:11434/api/", "http://localhost:11434/", "http://localhost:11434/api/tags")]
    [InlineData("https://GPU.LOCAL:8443/ollama/v1/", "https://gpu.local:8443/ollama", "https://gpu.local:8443/ollama/api/tags")]
    [InlineData("https://proxy.example/ollama/api", "https://proxy.example/ollama", "https://proxy.example/ollama/api/tags")]
    [InlineData("http://192.168.1.50:11434/my-v1", "http://192.168.1.50:11434/my-v1", "http://192.168.1.50:11434/my-v1/api/tags")]
    [InlineData("http://[::1]:11434/v1", "http://[::1]:11434/", "http://[::1]:11434/api/tags")]
    public void resolves_root_and_preserves_reverse_proxy_subpaths(string baseUrl, string expectedBase, string expectedTags)
    {
        OllamaEndpointUrl.TryResolve("openai-compatible", baseUrl, out var root, out var error).ShouldBeTrue();
        error.ShouldBeNull();
        root.ShouldNotBeNull();
        root!.ToString().ShouldBe(expectedBase);

        OllamaEndpointUrl.BuildApiUri(root, "api/tags").ToString().ShouldBe(expectedTags);
        OllamaEndpointUrl.BuildApiUri(root, "/api/tags").ToString().ShouldBe(expectedTags);
    }

    [Theory]
    [InlineData("anthropic", "http://localhost:11434/v1")]
    [InlineData("gemini", "http://localhost:11434/v1")]
    [InlineData("openai-compatible", null)]
    [InlineData("openai-compatible", "   ")]
    [InlineData("openai-compatible", "ftp://localhost:11434")]
    [InlineData("openai-compatible", "http://user:pass@localhost:11434/v1")]
    [InlineData("openai-compatible", "http://localhost:11434/v1?foo=bar")]
    [InlineData("openai-compatible", "http://localhost:11434/v1?")]
    [InlineData("openai-compatible", "http://localhost:11434/v1#section")]
    [InlineData("openai-compatible", "http://localhost:11434/v1@bad")]
    [InlineData("openai-compatible", "https://api.openai.com/v1")]
    [InlineData("openai-compatible", "https://API.OPENAI.COM/v1/chat")]
    [InlineData("openai-compatible", "https://api.openai.com./v1")]
    [InlineData("openai-compatible", "https://openrouter.ai/api/v1")]
    [InlineData("openai-compatible", "https://api.anthropic.com/custom")]
    [InlineData("openai-compatible", "https://generativelanguage.googleapis.com/v1beta/openai")]
    [InlineData("openai-compatible", "https://api.deepseek.com/v1")]
    [InlineData("openai-compatible", "https://api.groq.com/openai/v1")]
    [InlineData("openai-compatible", "https://api.mistral.ai/v1")]
    [InlineData("openai-compatible", "https://api.x.ai/v1")]
    [InlineData("openai-compatible", "https://api.search.brave.com/res/v1/web/search")]
    [InlineData("openai-compatible", "https://api.elevenlabs.io/v1")]
    public void rejects_invalid_and_hosted_provider_urls(string kind, string? baseUrl)
    {
        OllamaEndpointUrl.TryResolve(kind, baseUrl, out var root, out var error).ShouldBeFalse();
        root.ShouldBeNull();
        error.ShouldNotBeNullOrWhiteSpace();
    }
}
