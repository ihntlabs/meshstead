using System.Net;
using Meshstead.Providers;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Network;

public class GuardedOllamaTransportTests
{
    private sealed class StubResolver(Func<string, IPAddress[]> resolve) : IHostResolver
    {
        public int Calls { get; private set; }
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(resolve(host));
        }
    }

    [Fact]
    public void configures_hardened_sockets_http_handler()
    {
        var resolver = new StubResolver(_ => [IPAddress.Loopback]);
        using var transport = new GuardedOllamaTransport(resolver, GuardFloor.None);

        var handler = transport.Handler;
        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.UseCookies.ShouldBeFalse();
        handler.UseProxy.ShouldBeFalse();
        handler.PreAuthenticate.ShouldBeFalse();
        handler.Credentials.ShouldBeNull();
        handler.AutomaticDecompression.ShouldBe(DecompressionMethods.All);
        handler.ConnectTimeout.ShouldBe(TimeSpan.FromSeconds(10));
        handler.PooledConnectionLifetime.ShouldBe(TimeSpan.FromMinutes(2));
        handler.MaxResponseDrainSize.ShouldBe(0);
        handler.ConnectCallback.ShouldNotBeNull();
    }

    [Fact]
    public async Task translates_fetch_refused_exception_to_ollama_connection_refused_exception()
    {
        var resolver = new StubResolver(_ => [IPAddress.Parse("169.254.169.254")]);
        var dialed = false;
        var connector = new AdminGuardedConnector(resolver, GuardFloor.None, (_, _) =>
        {
            dialed = true;
            return ValueTask.FromResult<Stream>(new MemoryStream());
        });

        using var transport = new GuardedOllamaTransport(connector);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://metadata.google.internal/api/tags");

        var ex = await Should.ThrowAsync<OllamaConnectionRefusedException>(() =>
            transport.Create().SendAsync(request, CancellationToken.None));

        ex.InnerException.ShouldBeOfType<FetchRefusedException>();
        ex.Message.ShouldContain("metadata.google.internal");
        dialed.ShouldBeFalse();
        resolver.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task pins_dns_and_dials_checked_ip_through_admin_guarded_connector()
    {
        var expected = IPAddress.Parse("192.168.10.42");
        IPAddress? dialedIp = null;
        var resolver = new StubResolver(_ => [expected]);
        var connector = new AdminGuardedConnector(resolver, GuardFloor.None, (ep, _) =>
        {
            dialedIp = ep.Address;
            return ValueTask.FromException<Stream>(new IOException("stop after pin"));
        });

        using var transport = new GuardedOllamaTransport(connector);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://ollama.lan:11434/api/tags");

        await Should.ThrowAsync<HttpRequestException>(() =>
            transport.Create().SendAsync(request, CancellationToken.None));

        resolver.Calls.ShouldBe(1);
        dialedIp.ShouldBe(expected);
    }
}
