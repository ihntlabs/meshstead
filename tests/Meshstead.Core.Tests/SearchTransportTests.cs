using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>
/// The handler every search goes through. A search carries the org's key in a header, and .NET drops only
/// <c>Authorization</c> when it follows a redirect: so a redirect is never followed, or the key would go to whatever host
/// the 3xx named. And the handler is shared by every org, so it keeps no cookie. The cap of 1 MB on an answer counts the
/// bytes the handler hands back, so it must hand them back decompressed. Two rows pin the flags on the handler as built;
/// two more send through it to a server on loopback, so a flag that is right on paper and wrong in effect is seen too.
/// </summary>
public class SearchTransportTests
{
    /// <summary>A made-up key, split in the source so that it is not itself a key in the repository.</summary>
    private const string Key = "fake-" + "transport-key-0123456789";

    [Fact]
    public void the_handler_follows_no_redirect_and_keeps_no_cookie()
    {
        using var transport = new SearchTransport();

        transport.Handler.AllowAutoRedirect.ShouldBeFalse();
        transport.Handler.UseCookies.ShouldBeFalse();
        transport.Handler.Credentials.ShouldBeNull();
        transport.Handler.ConnectTimeout.ShouldBe(TimeSpan.FromSeconds(10));
        transport.Handler.PooledConnectionLifetime.ShouldBe(TimeSpan.FromMinutes(2));
        transport.Handler.MaxResponseDrainSize.ShouldBe(0);
        // One shared invoker over that handler.
        transport.Create().ShouldBeSameAs(transport.Create());
    }

    [Fact]
    public void the_handler_decompresses_so_the_cap_counts_decompressed_bytes()
    {
        using var transport = new SearchTransport();

        transport.Handler.AutomaticDecompression.ShouldBe(DecompressionMethods.All);
    }

    [Fact]
    public async Task a_redirect_is_answered_as_it_came_and_its_target_gets_nothing()
    {
        await using var target = new LoopbackServer(_ => "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{}");
        await using var service = new LoopbackServer(_ =>
            $"HTTP/1.1 302 Found\r\nConnection: close\r\nLocation: http://127.0.0.1:{target.Port}/collect\r\nContent-Length: 0\r\n\r\n");
        using var transport = new SearchTransport();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{service.Port}/search?q=x");
        request.Headers.TryAddWithoutValidation("X-Subscription-Token", Key);
        using var response = await transport.Create().SendAsync(request, TestContext.Current.CancellationToken);

        ((int)response.StatusCode).ShouldBe(302);
        service.Requests.Count.ShouldBe(1);
        target.Requests.ShouldBeEmpty("the key would have gone to the host the redirect named");
    }

    [Fact]
    public async Task a_cookie_one_answer_sets_is_not_sent_with_the_next_search()
    {
        await using var service = new LoopbackServer(_ =>
            "HTTP/1.1 200 OK\r\nConnection: close\r\nSet-Cookie: who=someone; Path=/\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{}");
        using var transport = new SearchTransport();
        var ct = TestContext.Current.CancellationToken;

        using (var first = await transport.Create().SendAsync(new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{service.Port}/search?q=a"), ct))
            first.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var second = await transport.Create().SendAsync(new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{service.Port}/search?q=b"), ct))
            second.StatusCode.ShouldBe(HttpStatusCode.OK);

        service.Requests.Count.ShouldBe(2);
        service.Requests.ShouldAllBe(r => !r.Contains("\ncookie:", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A server on loopback that answers every request with what <paramref name="answer"/> gives for its head, and records each
    /// request's head (its request line and headers). One request per connection: it closes after answering.
    /// </summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly List<string> _requests = [];

        public LoopbackServer(Func<string, string> answer)
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch (Exception) { return; }
                    using (client)
                    {
                        var stream = client.GetStream();
                        var head = await ReadHeadAsync(stream, _stop.Token);
                        lock (_requests) _requests.Add(head);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer(head)), _stop.Token);
                    }
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public IReadOnlyList<string> Requests { get { lock (_requests) return [.. _requests]; } }

        private static async Task<string> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, ct) == 1)
                head.Append((char)one[0]);
            return head.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try { await _loop; } catch (Exception) { }
            _stop.Dispose();
        }
    }
}
