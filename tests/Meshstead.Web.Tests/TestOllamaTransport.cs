using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Meshstead.Providers;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test transport for <see cref="IOllamaTransport"/>: records every outgoing HTTP request and returns
/// scripted responses (including streaming NDJSON bodies) without leaving the machine.
/// </summary>
public sealed class TestOllamaTransport : IOllamaTransport
{
    public const string DefaultTagsJson =
        """{"models":[{"name":"llama3.2:latest","size":2000000000,"digest":"sha256:abcdef012345","modified_at":"2026-01-01T00:00:00Z","details":{"family":"llama","parameter_size":"3.2B","quantization_level":"Q4_K_M"}}]}""";

    public sealed record Sent(string Method, string Url, IReadOnlyDictionary<string, string> Headers, string? Body);

    private readonly Handler _handler;
    private readonly HttpMessageInvoker _invoker;

    public TestOllamaTransport()
    {
        _handler = new Handler(this);
        _invoker = new HttpMessageInvoker(_handler, disposeHandler: false);
    }

    public ConcurrentQueue<Sent> Requests { get; } = new();

    private volatile Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer = DefaultAnswer;

    public HttpMessageInvoker Create() => _invoker;

    public void Respond(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _answer = handler;

    public void ServeTags(string json = DefaultTagsJson, HttpStatusCode status = HttpStatusCode.OK) =>
        _answer = (_, _) => Task.FromResult(JsonResponse(status, json));

    public void ServeDelete(HttpStatusCode status = HttpStatusCode.OK, string body = "") =>
        _answer = (_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });

    public void ServeNdjsonPull(params string[] lines) =>
        _answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(string.Join("\n", lines) + "\n", Encoding.UTF8, "application/x-ndjson"),
        });

    public void Reset()
    {
        Requests.Clear();
        _answer = DefaultAnswer;
    }

    private static Task<HttpResponseMessage> DefaultAnswer(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (request.Method == HttpMethod.Get && path.EndsWith("/api/tags", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, DefaultTagsJson));

        if (request.Method == HttpMethod.Post && path.EndsWith("/api/pull", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"status":"pulling manifest"}""" + "\n"
                    + """{"status":"downloading sha256:aaa","digest":"sha256:aaa","completed":500,"total":1000}""" + "\n"
                    + """{"status":"success"}""" + "\n",
                    Encoding.UTF8,
                    "application/x-ndjson"),
            });
        }

        if (request.Method == HttpMethod.Delete && path.EndsWith("/api/delete", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, """{"error":"not found"}"""));
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class Handler(TestOllamaTransport transport) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers
                .Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            transport.Requests.Enqueue(new Sent(request.Method.Method, request.RequestUri!.AbsoluteUri, headers, body));
            return await transport._answer(request, ct);
        }
    }
}
