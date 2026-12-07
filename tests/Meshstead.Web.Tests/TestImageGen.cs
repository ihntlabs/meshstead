using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Meshstead.ImageGen;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test transport for image generation: records every outgoing HTTP request and returns scripted responses
/// without leaving the machine. Reset by <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class TestImageGen : IImageGenTransport
{
    public static readonly byte[] PngBytes =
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

    public static string PngBase64 => Convert.ToBase64String(PngBytes);

    public static string OpenAiB64Fixture =>
        $$"""{"created":1700000000,"data":[{"b64_json":"{{PngBase64}}","revised_prompt":"A crisp blue circle on white."}]}""";

    public static string GeminiInlineFixture =>
        $$$"""{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"{{{PngBase64}}}"}}]},"finishReason":"STOP"}]}""";

    public static string GeminiImagenFixture =>
        $$"""{"predictions":[{"bytesBase64Encoded":"{{PngBase64}}","mimeType":"image/png"}]}""";

    public sealed record Sent(string Method, string Url, IReadOnlyDictionary<string, string> Headers, string? Body);

    private readonly Handler _handler;
    private readonly HttpMessageInvoker _invoker;

    public TestImageGen()
    {
        _handler = new Handler(this);
        _invoker = new HttpMessageInvoker(_handler, disposeHandler: false);
    }

    public ConcurrentQueue<Sent> Requests { get; } = new();

    private volatile Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer = Json(OpenAiB64Fixture);

    public HttpMessageInvoker Create() => _invoker;

    public void Serve(string json) => _answer = Json(json);

    public void Respond(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _answer = handler;

    public void Status(HttpStatusCode status, string body = "{}") => _answer = (_, _) => Task.FromResult(Answer(status, body));

    public void Reset()
    {
        Requests.Clear();
        _answer = Json(OpenAiB64Fixture);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Json(string json) =>
        (_, _) => Task.FromResult(Answer(HttpStatusCode.OK, json));

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class Handler(TestImageGen imageGen) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            imageGen.Requests.Enqueue(new Sent(request.Method.Method, request.RequestUri!.AbsoluteUri, headers,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return await imageGen._answer(request, ct);
        }
    }
}
