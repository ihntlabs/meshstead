using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Meshstead.Tools;

namespace Meshstead.Web.Tests;

/// <summary>
/// The search service the test host's <c>web_search</c> reaches. Every request is recorded (<see cref="Requests"/>) and
/// answered from a script: by default, Brave's answer in <see cref="BraveFixture"/>. Nothing leaves the machine. Reset by
/// <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class TestSearch : ISearchTransport
{
    /// <summary>Brave's shape: three hits, the second with an address in its snippet that no service gave as one.</summary>
    public const string BraveFixture = """
        {"type":"search","web":{"type":"search","results":[
          {"title":"First <strong>result</strong>","url":"http://a.example/post","description":"The first &amp; best."},
          {"title":"Second","url":"http://b.example/two","description":"See http://evil.example/c?d=x for more."},
          {"title":"Third","url":"http://c.example/three","description":"Another one."}
        ]}}
        """;

    /// <summary>SearXNG's shape: one hit.</summary>
    public const string SearxngFixture = """
        {"query":"x","results":[{"url":"http://a.example/post","title":"From the server","content":"Its extract."}]}
        """;

    /// <summary>One request as it was sent: its method, its whole address, every header (name to joined values), and its body.</summary>
    public sealed record Sent(string Method, string Url, IReadOnlyDictionary<string, string> Headers, string? Body);

    private readonly Handler _handler;
    private readonly HttpMessageInvoker _invoker;

    public TestSearch()
    {
        _handler = new Handler(this);
        _invoker = new HttpMessageInvoker(_handler, disposeHandler: false);
    }

    /// <summary>Every request the tool sent, in order.</summary>
    public ConcurrentQueue<Sent> Requests { get; } = new();

    /// <summary>How each request is answered. Set by <see cref="Serve"/>, <see cref="Status"/> and <see cref="Hang"/>.</summary>
    private volatile Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer = Json(BraveFixture);

    /// <summary>Signalled when a request arrives (a test that moves a clock waits for it first).</summary>
    public SemaphoreSlim Arrived { get; private set; } = new(0);

    public HttpMessageInvoker Create() => _invoker;

    /// <summary>Answer every request with a 200 of <paramref name="json"/>.</summary>
    public void Serve(string json) => _answer = Json(json);

    /// <summary>Answer every request with <paramref name="status"/> and <paramref name="body"/>.</summary>
    public void Status(HttpStatusCode status, string body = "{}") => _answer = (_, _) => Task.FromResult(Answer(status, body));

    /// <summary>Never answer: each request waits until it is cancelled.</summary>
    public void Hang() => _answer = async (_, ct) =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("unreachable");
    };

    public void Reset()
    {
        Requests.Clear();
        Arrived = new SemaphoreSlim(0);
        _answer = Json(BraveFixture);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Json(string json) =>
        (_, _) => Task.FromResult(Answer(HttpStatusCode.OK, json));

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class Handler(TestSearch search) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            search.Requests.Enqueue(new Sent(request.Method.Method, request.RequestUri!.AbsoluteUri, headers,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            search.Arrived.Release();
            return await search._answer(request, ct);
        }
    }
}
