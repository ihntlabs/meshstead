using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.ImageGen;

namespace Meshstead.Core.Tests.ImageGen;

public class ImageGenClientTests
{
    private static readonly byte[] PngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82,
    ];

    private static string PngB64 => Convert.ToBase64String(PngBytes);

    private sealed class ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        public List<(string Method, string Url, Dictionary<string, string> Headers, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, headers, body));
            return await handle(request, ct);
        }
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task openai_gpt_image_omits_response_format_and_decodes_b64()
    {
        var handler = new ScriptedHandler((_, _) => Task.FromResult(JsonResp(HttpStatusCode.OK,
            $$"""{"data":[{"b64_json":"{{PngB64}}","revised_prompt":"A sunny meadow"}]}""")));
        using var invoker = new HttpMessageInvoker(handler);
        var provider = new OpenAiImageGenProvider();

        var answer = await provider.GenerateAsync(
            new ImageGenRequest("sunny meadow", "gpt-image-1", "1536x1024", "high"),
            new ImageGenAccess("https://api.openai.com/v1", "sk-openai-test-123456"),
            invoker,
            CancellationToken.None);

        answer.Fault.ShouldBeNull();
        answer.ImageBytes.ShouldBe(PngBytes);
        answer.MediaType.ShouldBe("image/png");
        answer.RevisedPrompt.ShouldBe("A sunny meadow");

        var req = handler.Requests.Single();
        req.Url.ShouldBe("https://api.openai.com/v1/images/generations");
        req.Headers["Authorization"].ShouldBe("Bearer sk-openai-test-123456");

        using var sent = JsonDocument.Parse(req.Body!);
        sent.RootElement.TryGetProperty("response_format", out _).ShouldBeFalse();
        sent.RootElement.GetProperty("size").GetString().ShouldBe("1536x1024");
        sent.RootElement.GetProperty("quality").GetString().ShouldBe("high");
    }

    [Fact]
    public async Task openai_dalle3_maps_size_and_quality_and_requests_b64()
    {
        var handler = new ScriptedHandler((_, _) => Task.FromResult(JsonResp(HttpStatusCode.OK,
            $$"""{"data":[{"b64_json":"{{PngB64}}"}]}""")));
        using var invoker = new HttpMessageInvoker(handler);
        var provider = new OpenAiImageGenProvider();

        var answer = await provider.GenerateAsync(
            new ImageGenRequest("mountain lake", "dall-e-3", "1536x1024", "high"),
            new ImageGenAccess("https://api.openai.com/v1", "sk-openai-test-123456"),
            invoker,
            CancellationToken.None);

        answer.Fault.ShouldBeNull();
        using var sent = JsonDocument.Parse(handler.Requests.Single().Body!);
        sent.RootElement.GetProperty("response_format").GetString().ShouldBe("b64_json");
        sent.RootElement.GetProperty("size").GetString().ShouldBe("1792x1024");
        sent.RootElement.GetProperty("quality").GetString().ShouldBe("hd");
    }

    [Fact]
    public async Task openai_url_fallback_fetches_without_auth_header_and_verifies_magic_bytes()
    {
        var handler = new ScriptedHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
                return Task.FromResult(JsonResp(HttpStatusCode.OK, """{"data":[{"url":"https://cdn.example/img.png"}]}"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(PngBytes),
            });
        });
        using var invoker = new HttpMessageInvoker(handler);
        var provider = new OpenAiImageGenProvider();

        var answer = await provider.GenerateAsync(
            new ImageGenRequest("cat", "flux-schnell", "auto", "auto"),
            new ImageGenAccess("https://custom.example/v1", "sk-secret-key-999999"),
            invoker,
            CancellationToken.None);

        answer.Fault.ShouldBeNull();
        answer.ImageBytes.ShouldBe(PngBytes);
        answer.MediaType.ShouldBe("image/png");
        handler.Requests.Count.ShouldBe(2);
        handler.Requests[1].Url.ShouldBe("https://cdn.example/img.png");
        handler.Requests[1].Headers.ContainsKey("Authorization").ShouldBeFalse();
    }

    [Fact]
    public async Task openai_scrubs_api_key_from_error_diagnostics()
    {
        const string key = "sk-secret-key-999999";
        var handler = new ScriptedHandler((_, _) => Task.FromResult(JsonResp(HttpStatusCode.Unauthorized,
            $$$"""{"error":{"message":"Invalid key {{{key}}} provided"}}""")));
        using var invoker = new HttpMessageInvoker(handler);
        var provider = new OpenAiImageGenProvider();

        var answer = await provider.GenerateAsync(
            new ImageGenRequest("cat", "gpt-image-1", "auto", "auto"),
            new ImageGenAccess("https://api.openai.com/v1", key),
            invoker,
            CancellationToken.None);

        answer.Fault.ShouldBe(ImageGenFault.KeyRefused);
        answer.StatusCode.ShouldBe(401);
        answer.Diagnostic.ShouldNotBeNull();
        answer.Diagnostic.ShouldNotContain(key);
        answer.Diagnostic.ShouldContain("[redacted]");
    }

    [Fact]
    public async Task gemini_native_image_uses_generate_content_and_header_auth()
    {
        var handler = new ScriptedHandler((_, _) => Task.FromResult(JsonResp(HttpStatusCode.OK,
            $$$"""{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"{{{PngB64}}}"}}]},"finishReason":"STOP"}]}""")));
        using var invoker = new HttpMessageInvoker(handler);
        var provider = new GeminiImageGenProvider();

        var answer = await provider.GenerateAsync(
            new ImageGenRequest("blue heron", "gemini-2.5-flash-image", "1536x1024", "auto"),
            new ImageGenAccess("https://generativelanguage.googleapis.com/v1beta", "AIzaSyTestKey123456"),
            invoker,
            CancellationToken.None);

        answer.Fault.ShouldBeNull();
        answer.ImageBytes.ShouldBe(PngBytes);
        answer.MediaType.ShouldBe("image/png");

        var req = handler.Requests.Single();
        req.Url.ShouldBe("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash-image:generateContent");
        req.Headers["x-goog-api-key"].ShouldBe("AIzaSyTestKey123456");

        using var sent = JsonDocument.Parse(req.Body!);
        var genConfig = sent.RootElement.GetProperty("generationConfig");
        genConfig.GetProperty("responseModalities").EnumerateArray().Select(e => e.GetString()).ShouldBe(["IMAGE", "TEXT"]);
        genConfig.GetProperty("imageConfig").GetProperty("aspectRatio").GetString().ShouldBe("3:2");
    }

    [Fact]
    public async Task gemini_imagen_uses_predict_and_maps_safety_filter()
    {
        var handler = new ScriptedHandler((_, _) => Task.FromResult(JsonResp(HttpStatusCode.OK,
            $$"""{"predictions":[{"bytesBase64Encoded":"{{PngB64}}"}]}""")));
        using var invoker = new HttpMessageInvoker(handler);
        var provider = new GeminiImageGenProvider();

        var ok = await provider.GenerateAsync(
            new ImageGenRequest("red barn", "imagen-3.0-generate-002", "1024x1536", "auto"),
            new ImageGenAccess("https://generativelanguage.googleapis.com/v1beta", "AIzaSyTestKey123456"),
            invoker,
            CancellationToken.None);

        ok.Fault.ShouldBeNull();
        ok.ImageBytes.ShouldBe(PngBytes);
        handler.Requests.Single().Url.ShouldBe("https://generativelanguage.googleapis.com/v1beta/models/imagen-3.0-generate-002:predict");

        var safetyHandler = new ScriptedHandler((_, _) => Task.FromResult(JsonResp(HttpStatusCode.OK,
            """{"candidates":[{"finishReason":"IMAGE_SAFETY"}]}""")));
        using var safetyInvoker = new HttpMessageInvoker(safetyHandler);
        var blocked = await provider.GenerateAsync(
            new ImageGenRequest("blocked", "gemini-2.5-flash-image", "auto", "auto"),
            new ImageGenAccess("https://generativelanguage.googleapis.com/v1beta", "AIzaSyTestKey123456"),
            safetyInvoker,
            CancellationToken.None);

        blocked.Fault.ShouldBe(ImageGenFault.ContentFiltered);
    }

    [Fact]
    public async Task gemini_rejects_malformed_model_id()
    {
        var handler = new ScriptedHandler((_, _) => throw new InvalidOperationException("should not send"));
        using var invoker = new HttpMessageInvoker(handler);
        var provider = new GeminiImageGenProvider();

        var answer = await provider.GenerateAsync(
            new ImageGenRequest("cat", "../evil", "auto", "auto"),
            new ImageGenAccess("https://generativelanguage.googleapis.com/v1beta", "AIzaSyTestKey123456"),
            invoker,
            CancellationToken.None);

        answer.Fault.ShouldBe(ImageGenFault.BadRequest);
        handler.Requests.ShouldBeEmpty();
    }
}
