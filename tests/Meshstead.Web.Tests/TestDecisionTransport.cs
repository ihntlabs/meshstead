using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Meshstead.Decisions;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test transport for System-One decision classification: records every outgoing HTTP request and returns
/// scripted responses without leaving the machine. Reset by <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class TestDecisionTransport : IDecisionTransport
{
    public static string DefaultNoulOkFixture(double noul = 0.92, double confidence = 0.94, string model = "gemini-decision-2") =>
        $$$"""{"model":"{{{model}}}","answers":{"is_failure":{"type":"noul","noul":{{{noul.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},"confidence":{{{confidence.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}}},"usage":{"total_input_tokens":42,"total_output_tokens":0}}""";

    public sealed record Sent(string Method, string Url, IReadOnlyDictionary<string, string> Headers, string? Body);

    private readonly Handler _handler;
    private readonly HttpMessageInvoker _invoker;

    public TestDecisionTransport()
    {
        _handler = new Handler(this);
        _invoker = new HttpMessageInvoker(_handler, disposeHandler: false);
    }

    public ConcurrentQueue<Sent> Requests { get; } = new();

    private volatile Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer = Json(DefaultNoulOkFixture());

    public HttpMessageInvoker Create() => _invoker;

    public void Serve(string json) => _answer = Json(json);

    public void Respond(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _answer = handler;

    public void Status(HttpStatusCode status, string body = "{}") => _answer = (_, _) => Task.FromResult(Answer(status, body));

    public void Reset()
    {
        Requests.Clear();
        _answer = Json(DefaultNoulOkFixture());
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Json(string json) =>
        (_, _) => Task.FromResult(Answer(HttpStatusCode.OK, json));

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class Handler(TestDecisionTransport transport) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            transport.Requests.Enqueue(new Sent(request.Method.Method, request.RequestUri!.AbsoluteUri, headers,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return await transport._answer(request, ct);
        }
    }
}
