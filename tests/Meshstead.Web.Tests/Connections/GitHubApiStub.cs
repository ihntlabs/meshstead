using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// Test-only: the GitHub API a connection's candidate check reaches in the test host, and the arm of the connection transport
/// that answers it. GitHub's catalog kind checks over https, which the fixture's plain-HTTP loopback server cannot terminate, so
/// this arm answers those requests in the handler itself - before any socket or TLS - from a script by path, records each with
/// its <c>Authorization</c> header (<see cref="Requests"/>), and can be taken offline (<see cref="Offline"/>); every request to
/// any other host falls through to the guarded transport it wraps. The edge this stands at is the one tests replace
/// (<see cref="IConnectionTransport"/>, "Tests replace it"); the signing and origin checks above it run for real. Reset by
/// <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class GitHubApiStub : IConnectionTransport
{
    private readonly ConcurrentDictionary<string, (int Status, byte[] Body)> _routes = new(StringComparer.Ordinal);

    /// <summary>One request as it arrived: method, the <c>Host</c> header, path and the <c>Authorization</c> header (empty for none).</summary>
    public sealed record Request(string Method, string Host, string Path, string Authorization);

    /// <summary>Every request the arm answered, in order.</summary>
    public ConcurrentQueue<Request> Requests { get; } = new();

    /// <summary>When true, the arm answers nothing: every request to the API fails as one the server could not be reached.</summary>
    public bool Offline { get; set; }

    /// <summary>The guarded transport every non-API request falls through to, set by the fixture when the host is built.</summary>
    public Func<IReadOnlyList<ApprovedDestination>, HttpMessageHandler>? Fallback { get; set; }

    /// <summary>Answers <paramref name="path"/> with <paramref name="status"/> and a JSON body; a path with no script answers 404, as the real API does.</summary>
    public void Answer(string path, int status, string json) => _routes[path] = (status, Encoding.UTF8.GetBytes(json));

    public void Reset()
    {
        _routes.Clear();
        Requests.Clear();
        Offline = false;
    }

    public HttpMessageHandler Create(IReadOnlyList<ApprovedDestination> destinations) =>
        new Arm(this, Fallback?.Invoke(destinations) ?? new HttpClientHandler());

    private HttpResponseMessage Answer(string path)
    {
        if (Offline) throw new HttpRequestException("connection refused");
        var (status, body) = _routes.TryGetValue(path, out var answer) ? answer : (404, "{}"u8.ToArray());
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) };
    }

    private sealed class Arm : HttpMessageHandler
    {
        private readonly GitHubApiStub _stub;
        private readonly HttpMessageInvoker _inner;

        public Arm(GitHubApiStub stub, HttpMessageHandler inner)
        {
            _stub = stub;
            _inner = new HttpMessageInvoker(inner, disposeHandler: true);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri is { } uri && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                _stub.Requests.Enqueue(new Request(request.Method.Method, uri.Host, uri.AbsolutePath, request.Headers.Authorization?.ToString() ?? ""));
                return Task.FromResult(_stub.Answer(uri.AbsolutePath));
            }
            // Not the API: the guarded transport's own handler, exactly as without the arm.
            return _inner.SendAsync(request, ct);
        }

        protected override void Dispose(bool disposing) => _inner.Dispose();
    }
}
