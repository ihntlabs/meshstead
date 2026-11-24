using System.Net;
using Meshstead.Connections;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The broker's upstream transport (credential-brokered Git, Task 7): the production handler is web_fetch's guarded shape with
/// decompression forced off - an encoded Git response passes as encoded bytes with its representation headers, never silently
/// transformed while keeping an old length - and the broker's own client factory gives every request an infinite timeout, so the
/// upstream cannot be cut by HttpClient's 100-second default while a large packfile streams.
/// </summary>
public sealed class GitUpstreamTransportTests
{
    private static SocketsHttpHandler NewHandler() =>
        (SocketsHttpHandler)new GuardedGitUpstreamTransport(new GuardedConnector(
            new Egress.StrictResolver(), new HashSet<string>(), GuardedConnector.DialAsync, Egress.EgressHarness.ComposeFloor)).Create();

    [Fact]
    public void the_upstream_handler_answers_only_to_the_provider_never_decodes_and_never_reuses()
    {
        var handler = NewHandler();

        handler.AutomaticDecompression.ShouldBe(DecompressionMethods.None);
        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.UseProxy.ShouldBeFalse();
        handler.Proxy.ShouldBeNull();
        handler.UseCookies.ShouldBeFalse();
        handler.CookieContainer.Count.ShouldBe(0);
        handler.PreAuthenticate.ShouldBeFalse();
        handler.Credentials.ShouldBeNull();
        // A connection opened for one request is never handed to another: the pool renews at once.
        handler.PooledConnectionLifetime.ShouldBe(TimeSpan.Zero);
        // Nothing of a cut response is drained on the caller's time.
        handler.MaxResponseDrainSize.ShouldBe(0);
        // Every connection goes through the guarded connector, which holds the floor.
        handler.ConnectCallback.ShouldNotBeNull();
    }

    [Fact]
    public void every_create_makes_a_handler_of_its_own()
    {
        var transport = new GuardedGitUpstreamTransport(new GuardedConnector(
            new Egress.StrictResolver(), new HashSet<string>(), GuardedConnector.DialAsync, Egress.EgressHarness.ComposeFloor));

        var first = transport.Create();
        var second = transport.Create();

        first.ShouldNotBeSameAs(second);
    }

    [Fact]
    public void the_broker_client_factory_gives_every_request_an_infinite_timeout()
    {
        using var client = GitHttpBroker.NewClient(new StubHandler());

        client.Timeout.ShouldBe(Timeout.InfiniteTimeSpan);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
