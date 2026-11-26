using System.Net;
using System.Text;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only: the HTTP side of every openai-compatible provider in the test host. Each request gets the one
/// canned answer set here (404 with an empty JSON body until a test sets one). Reset by the fixture.
/// </summary>
public sealed class ProviderStub : HttpMessageHandler
{
    private volatile Canned _answer = Default;
    private volatile Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _handler;

    private sealed record Canned(HttpStatusCode Status, string Body);

    private static readonly Canned Default = new(HttpStatusCode.NotFound, "{}");

    /// <summary>Every request from now on gets <paramref name="status"/> with <paramref name="body"/> as JSON.</summary>
    public void Answer(HttpStatusCode status, string body)
    {
        _handler = null;
        _answer = new Canned(status, body);
    }

    /// <summary>Intercepts requests dynamically (e.g. to hang, ignore cancellation, or inspect the body).</summary>
    public void Handle(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) =>
        _handler = handler;

    public void Reset()
    {
        _handler = null;
        _answer = Default;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_handler is { } handler) return handler(request, ct);
        var answer = _answer;
        return Task.FromResult(new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") });
    }
}
