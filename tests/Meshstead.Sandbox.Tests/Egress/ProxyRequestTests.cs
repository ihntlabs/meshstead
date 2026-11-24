using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Sandbox.Tests.Api;

namespace Meshstead.Sandbox.Tests.Egress;

/// <summary>The one request head the service reads from a workspace before it asks the core.</summary>
public class ProxyRequestTests
{
    /// <summary>
    /// A head is read only up to 16 KiB, its blank line included, and only for 10 seconds; anything longer or slower is refused, as is a
    /// connection that closes first. The controls: a head of exactly 16 KiB, and one that ends just inside the time.
    /// </summary>
    [Theory]
    [InlineData("a head of exactly 16 KiB (control)", true)]
    [InlineData("a head of 16 KiB and one byte", false)]
    [InlineData("no end in more than 16 KiB", false)]
    [InlineData("the end at 9.9 s (control)", true)]
    [InlineData("no end within 10 s", false)]
    [InlineData("a connection that closes before the end", false)]
    public async Task headers_over_16_kb_or_slower_than_10_s_are_refused(string row, bool read)
    {
        var time = new ManualTime();
        var (workspace, service) = await PairAsync();
        using var _ = workspace;
        using var __ = service;
        var start = "CONNECT pypi.test:443 HTTP/1.1\r\nX-Pad: ";
        string Head(int length) => start + new string('a', length - start.Length - 4) + "\r\n\r\n";

        var reading = ProxyRequest.ReadAsync(service, time, default);
        switch (row)
        {
            case "a head of exactly 16 KiB (control)":
                await workspace.WriteAsync(Encoding.ASCII.GetBytes(Head(ProxyRequest.MaxHeadBytes)));
                break;
            case "a head of 16 KiB and one byte":
                await workspace.WriteAsync(Encoding.ASCII.GetBytes(Head(ProxyRequest.MaxHeadBytes + 1)));
                break;
            case "no end in more than 16 KiB":
                await workspace.WriteAsync(Encoding.ASCII.GetBytes(start + new string('a', 2 * ProxyRequest.MaxHeadBytes)));
                break;
            case "the end at 9.9 s (control)":
                await workspace.WriteAsync(Encoding.ASCII.GetBytes("CONNECT pypi.test:443 HTTP/1.1\r\n"));
                time.Advance(TimeSpan.FromSeconds(9.9));
                await workspace.WriteAsync("\r\n"u8.ToArray());
                break;
            case "no end within 10 s":
                await workspace.WriteAsync(Encoding.ASCII.GetBytes("CONNECT pypi.test:443 HTTP/1.1\r\n"));
                await Task.Delay(50);
                time.Advance(ProxyRequest.HeadTime);
                break;
            default:
                await workspace.WriteAsync(Encoding.ASCII.GetBytes("CONNECT pypi.test:443 HTTP/1.1\r\n"));
                workspace.Socket.Shutdown(SocketShutdown.Send);
                break;
        }
        var request = await reading.WaitAsync(TimeSpan.FromSeconds(10));

        if (!read)
        {
            request.ShouldBeNull();
            return;
        }
        request.ShouldNotBeNull();
        (request.Kind, request.Host, request.Port).ShouldBe((EgressKind.Connect, "pypi.test", 443));
    }

    /// <summary>
    /// <c>CONNECT host:port</c> and an absolute-form <c>http://</c> request are read, with their version 1.1 or 1.0, and a path with its one
    /// <c>Host</c> (<see cref="an_origin_form_request_is_framed_for_its_one_plain_host_on_443"/>); nothing else is. What the
    /// workspace sent behind the head is kept apart, unread, even when it looks like another request.
    /// </summary>
    [Theory]
    [InlineData("CONNECT pypi.test:443 HTTP/1.1", "Connect pypi.test 443")]
    [InlineData("CONNECT pypi.test:443 HTTP/1.0", "Connect pypi.test 443")]
    [InlineData("CONNECT 93.184.216.34:443 HTTP/1.1", "Connect 93.184.216.34 443")]
    [InlineData("CONNECT [2001:db8::1]:443 HTTP/1.1", "Connect [2001:db8::1] 443")]
    [InlineData("CONNECT Files.Pypi_Hosted.test:8443 HTTP/1.1", "Connect Files.Pypi_Hosted.test 8443")]
    [InlineData("GET http://pypi.test/simple/ HTTP/1.1", "Http pypi.test 80")]
    [InlineData("POST http://pypi.test:8080?x=1 HTTP/1.1", "Http pypi.test 8080")]
    [InlineData("GET HTTP://Pypi.test#top HTTP/1.0", "Http Pypi.test 80")]
    [InlineData("GET / HTTP/1.1", "Http x 443")]
    [InlineData("GET / HTTP/1.0", null)]
    [InlineData("get / HTTP/1.1", null)]
    [InlineData("GET https://pypi.test/ HTTP/1.1", null)]
    [InlineData("GET ftp://pypi.test/ HTTP/1.1", null)]
    [InlineData("connect pypi.test:443 HTTP/1.1", null)]
    [InlineData("CONNECT pypi.test:443 HTTP/2", null)]
    [InlineData("CONNECT pypi.test:443 http/1.1", null)]
    [InlineData("CONNECT pypi.test:443", null)]
    [InlineData("CONNECT pypi.test:443 HTTP/1.1 extra", null)]
    [InlineData("CONNECT  pypi.test:443 HTTP/1.1", null)]
    [InlineData(" CONNECT pypi.test:443 HTTP/1.1", null)]
    [InlineData("CONNECT pypi.test:443\tHTTP/1.1", null)]
    [InlineData("PRI * HTTP/2.0", null)]
    [InlineData("", null)]
    public async Task connect_and_absolute_form_are_read_and_nothing_else_is(string line, string? expected)
    {
        var request = await ReadAsync(line, behind: "CONNECT other.test:443 HTTP/1.1\r\n\r\n");

        if (expected is null)
        {
            request.ShouldBeNull();
            return;
        }
        request.ShouldNotBeNull();
        $"{request.Kind} {request.Host} {request.Port}".ShouldBe(expected);
        Encoding.ASCII.GetString(request.Head.Span).ShouldBe(line + "\r\nHost: x\r\n\r\n");
        Encoding.ASCII.GetString(request.After.Span).ShouldBe("CONNECT other.test:443 HTTP/1.1\r\n\r\n");
    }

    /// <summary>
    /// A path with exactly one <c>Host</c> that is a plain host, with no port or <c>:443</c>, is framed as plain HTTP for that host on 443: the
    /// form a client sends down a Unix socket it was told to use. The head and what is behind it are passed on as they came.
    /// </summary>
    [Theory]
    [InlineData("Host: api.example.com")]
    [InlineData("Host: api.example.com:443")]
    [InlineData("host:api.example.com")]
    [InlineData("HOST: \t api.example.com \t")]
    [InlineData("Accept: a, b\r\nHost: api.example.com\r\nX-Host: other.example.com\r\nAuthorization: token x")]
    public async Task an_origin_form_request_is_framed_for_its_one_plain_host_on_443(string headers)
    {
        var head = $"POST /user?per_page=1 HTTP/1.1\r\n{headers}\r\n\r\n";

        var request = await ReadHeadAsync(head, behind: "GET /second HTTP/1.1\r\nHost: other.example.com\r\n\r\n");

        request.ShouldNotBeNull();
        (request.Kind, request.Host, request.Port).ShouldBe((EgressKind.Http, "api.example.com", 443));
        Encoding.ASCII.GetString(request.Head.Span).ShouldBe(head);
        Encoding.ASCII.GetString(request.After.Span).ShouldBe("GET /second HTTP/1.1\r\nHost: other.example.com\r\n\r\n");
    }

    /// <summary>Any other shape of an origin-form request is refused, as an unreadable one is. The last row is the control.</summary>
    [Theory]
    [InlineData("GET /user HTTP/1.1", "Accept: x", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com\r\nHost: api.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com\r\nhost: evil.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com:80", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com:0443", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com:8443", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com:", false)]
    [InlineData("GET /user HTTP/1.1", "Host: user@api.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host: [2001:db8::1]", false)]
    [InlineData("GET /user HTTP/1.1", "Host: [2001:db8::1]:443", false)]
    [InlineData("GET /user HTTP/1.1", "Host:", false)]
    [InlineData("GET /user HTTP/1.1", "Host:   ", false)]
    [InlineData("GET /user HTTP/1.1", "Host: long", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com, evil.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com/x", false)]
    [InlineData("GET /user HTTP/1.1", "Host : api.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host : evil.example.com\r\nHost: api.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com\r\n folded", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com\r\n folded: with a colon", false)]
    [InlineData("GET /user HTTP/1.1", "Accept: x\r\n\tfolded: with a colon\r\nHost: api.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Accept: x\r\n\tfolded\r\nHost: api.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com\r\nno colon here", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com\r\n: no name", false)]
    [InlineData("GET /user HTTP/1.1", "Accept: x\nHost: evil.example.com\r\nHost: api.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host: api.example.com\rX: y", false)]
    [InlineData("GET //user HTTP/1.1", "Host: api.example.com", false)]
    [InlineData("GET * HTTP/1.1", "Host: api.example.com", false)]
    [InlineData("OPTIONS * HTTP/1.1", "Host: api.example.com", false)]
    [InlineData("CONNECT /user HTTP/1.1", "Host: api.example.com", false)]
    [InlineData("GET user HTTP/1.1", "Host: api.example.com", false)]
    [InlineData("GET /user HTTP/1.0", "Host: api.example.com", false)]
    [InlineData("GET /user HTTP/1.1", "Host: longest", true)]
    public async Task an_origin_form_request_of_any_other_shape_is_refused(string line, string headers, bool read)
    {
        headers = headers.Replace("longest", new string('a', EgressWire.MaxHostLength), StringComparison.Ordinal)
            .Replace("long", new string('a', EgressWire.MaxHostLength + 1), StringComparison.Ordinal);

        var request = await ReadHeadAsync($"{line}\r\n{headers}\r\n\r\n", behind: "");

        (request is not null).ShouldBe(read);
    }

    /// <summary>
    /// No host with userinfo, a space, a percent sign, a path or any character outside a name's, and no port that is not 1 to 65535 in its
    /// one spelling, is framed: so nothing but a name and a number ever reaches the core. The controls: 65535, and a host of 255 characters.
    /// </summary>
    [Theory]
    [InlineData("CONNECT user@pypi.test:443 HTTP/1.1", false)]
    [InlineData("CONNECT user:secret@pypi.test:443 HTTP/1.1", false)]
    [InlineData("GET http://user@pypi.test/ HTTP/1.1", false)]
    [InlineData("GET http://user:secret@pypi.test/ HTTP/1.1", false)]
    [InlineData("CONNECT pypi .test:443 HTTP/1.1", false)]
    [InlineData("CONNECT pypi%2etest:443 HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test/x:443 HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test:443/x HTTP/1.1", false)]
    [InlineData("CONNECT pypi\u00e9.test:443 HTTP/1.1", false)]
    [InlineData("CONNECT :443 HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test: HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test:0 HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test:0443 HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test:+443 HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test:443x HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test:65536 HTTP/1.1", false)]
    [InlineData("CONNECT pypi.test:443:443 HTTP/1.1", false)]
    [InlineData("CONNECT [::1:443 HTTP/1.1", false)]
    [InlineData("CONNECT [::1]443 HTTP/1.1", false)]
    [InlineData("CONNECT []:443 HTTP/1.1", false)]
    [InlineData("CONNECT [::g]:443 HTTP/1.1", false)]
    [InlineData("GET http://pypi.test:/ HTTP/1.1", false)]
    [InlineData("long", false)]
    [InlineData("CONNECT pypi.test:65535 HTTP/1.1", true)]
    [InlineData("longest", true)]
    public async Task a_host_with_userinfo_spaces_or_a_bad_port_is_refused(string line, bool read)
    {
        if (line is "long" or "longest")
            line = $"CONNECT {new string('a', EgressWire.MaxHostLength + (line == "long" ? 1 : 0))}:443 HTTP/1.1";

        var request = await ReadAsync(line, behind: "");

        if (!read)
        {
            request.ShouldBeNull();
            return;
        }
        request.ShouldNotBeNull();
        // What is read the wire frames as it is.
        EgressWire.TryFormatPreamble(new EgressPreamble(WorkspaceKey.ForRoom(Guid.NewGuid()), request.Kind, request.Host, request.Port),
            new string('t', EgressWire.MinTokenLength), out _).ShouldBeTrue();
    }

    /// <summary>The request read from a workspace that sent <paramref name="line"/>, one header, the blank line and <paramref name="behind"/> at once.</summary>
    private static Task<ProxyRequest?> ReadAsync(string line, string behind) => ReadHeadAsync(line + "\r\nHost: x\r\n\r\n", behind);

    /// <summary>The request read from a workspace that sent the whole <paramref name="head"/> and <paramref name="behind"/> at once.</summary>
    private static Task<ProxyRequest?> ReadHeadAsync(string head, string behind) =>
        ProxyRequest.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(head + behind)), TimeProvider.System, default);

    /// <summary>Two ends of a loopback connection: the workspace's and the service's.</summary>
    private static async Task<(NetworkStream Workspace, NetworkStream Service)> PairAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        var server = await listener.AcceptTcpClientAsync();
        return (client.GetStream(), server.GetStream());
    }
}
