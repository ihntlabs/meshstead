using System.Net;
using System.Text;
using Meshstead.Providers;
using Shouldly;

namespace Meshstead.Core.Tests.Providers;

public class LocalProviderDiscoveryTests
{
    [Theory]
    [InlineData("http://localhost:11434")]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("http://127.0.0.1:11434/v1")]
    [InlineData("http://[::1]:1234/v1")]
    [InlineData("http://host.docker.internal:11434")]
    [InlineData("http://host.containers.internal:11434")]
    [InlineData("http://192.168.1.20:11434/v1")]
    [InlineData("http://10.0.0.5:1234/v1")]
    [InlineData("http://172.16.0.10:11434")]
    [InlineData("https://192.168.1.20:11434/v1")]
    public void allows_loopback_docker_host_and_rfc1918_urls(string url)
    {
        LocalProviderDiscovery.IsAllowedLocalProviderUrl(url).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://169.254.0.1:11434")]
    [InlineData("http://0.0.0.0:11434")]
    [InlineData("http://[::]:11434")]
    [InlineData("http://[fe80::1]:11434")]
    [InlineData("https://api.openai.com/v1")]
    [InlineData("http://8.8.8.8:11434")]
    [InlineData("http://user:pass@localhost:11434")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://localhost:11434")]
    [InlineData("http://172.32.0.1:11434")]
    public void rejects_metadata_unspecified_public_and_non_http_urls(string? url)
    {
        LocalProviderDiscovery.IsAllowedLocalProviderUrl(url).ShouldBeFalse();
    }

    [Fact]
    public async Task discovers_ollama_and_lm_studio_and_strips_custom_path_and_query()
    {
        var requested = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            lock (requested) requested.Add(url);

            return url switch
            {
                "http://localhost:11434/api/tags" => JsonResponse("""{"models":[{"name":"qwen2.5:14b"},{"name":"llama3.2:latest"},{"name":"qwen2.5:14b"}]}"""),
                "http://localhost:1234/v1/models" => JsonResponse("""{"data":[{"id":"lmstudio-community/qwen2.5-coder"},{"id":"mistral-7b"}]}"""),
                "http://192.168.1.50:8080/v1/models" => JsonResponse("""{"data":[{"id":"local-vllm"}]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });

        var discovery = new LocalProviderDiscovery(() => new HttpClient(handler, disposeHandler: false));
        var result = await discovery.DiscoverAsync("http://192.168.1.50:8080/secret/path?token=abc", CancellationToken.None);

        result.Runtimes.Count.ShouldBe(3);

        var custom = result.Runtimes.Single(r => r.BaseUrl == "http://192.168.1.50:8080/v1");
        custom.Kind.ShouldBe(LocalProviderDiscovery.KindOpenAiCompatible);
        custom.SuggestedSlug.ShouldBe("local-llm");
        custom.Models.ShouldBe(["local-vllm"]);

        var ollama = result.Runtimes.Single(r => r.BaseUrl == "http://localhost:11434/v1");
        ollama.Kind.ShouldBe(LocalProviderDiscovery.KindOllama);
        ollama.SuggestedSlug.ShouldBe("ollama");
        ollama.Models.ShouldBe(["llama3.2:latest", "qwen2.5:14b"]);

        var lmstudio = result.Runtimes.Single(r => r.BaseUrl == "http://localhost:1234/v1");
        lmstudio.Kind.ShouldBe(LocalProviderDiscovery.KindLmStudio);
        lmstudio.SuggestedSlug.ShouldBe("lmstudio");
        lmstudio.Models.ShouldBe(["lmstudio-community/qwen2.5-coder", "mistral-7b"]);

        // Custom path and query must never be sent.
        requested.ShouldNotContain(u => u.Contains("secret", StringComparison.Ordinal) || u.Contains("token=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task rejects_redirects_and_oversized_responses()
    {
        var oversized = "{\"models\":[{\"name\":\"" + new string('a', LocalProviderDiscovery.MaxResponseBytes + 1024) + "\"}]}";
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "http://localhost:11434/api/tags")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://evil.example/api/tags");
                return redirect;
            }
            if (url == "http://localhost:1234/v1/models")
                return JsonResponse(oversized);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var discovery = new LocalProviderDiscovery(() => new HttpClient(handler, disposeHandler: false));
        var result = await discovery.DiscoverAsync(null, CancellationToken.None);

        result.Runtimes.ShouldBeEmpty();
    }

    [Fact]
    public async Task openai_compatible_factory_allows_keyless_test_only_for_allowed_local_urls()
    {
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.ToString() == "http://localhost:11434/v1/models")
                return JsonResponse("""{"object":"list","data":[{"id":"llama3.2:latest","object":"model"}]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var factory = new OpenAiCompatibleClientFactory(
            new ProviderDirectory(new Dictionary<string, ProviderSettings>(), null!, null!),
            http: http);

        var localOk = await factory.TestAsync(ProviderKinds.OpenAiCompatible, "http://localhost:11434/v1", null, CancellationToken.None);
        localOk.Ok.ShouldBeTrue();
        localOk.ModelCount.ShouldBe(1);

        var publicDenied = await factory.TestAsync(ProviderKinds.OpenAiCompatible, "https://api.openai.com/v1", null, CancellationToken.None);
        publicDenied.Ok.ShouldBeFalse();
        publicDenied.Error.ShouldBe("API key is required.");

        var metadataDenied = await factory.TestAsync(ProviderKinds.OpenAiCompatible, "http://169.254.169.254/v1", null, CancellationToken.None);
        metadataDenied.Ok.ShouldBeFalse();
        metadataDenied.Error.ShouldBe("API key is required.");
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
