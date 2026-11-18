using System.Net;
using System.Net.Sockets;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.Connections;

/// <summary>
/// What a tool is handed for a connection (HA-first plan, Tasks T2, T4 and H1): its id and its origin's canonical text, which an every-time
/// approval is keyed by (<c>ha-every:{connectionId}|{origin}|{domain}</c>), and the signing client (<see cref="ConnectionAccess.SignedClient"/>),
/// which sends the secret only to a recorded origin and lets nothing of the request out in an error. The rules a tool reaches through a
/// whole call, with the production transport and a fake service on loopback, are the Web suite's <c>ConnectionAccessSpecs</c>.
/// </summary>
public class ConnectionUseTests
{
    private const string Token = "ztk-PLAIN-core-connection-4Kd9Qe2Rw7Ty";

    [Fact]
    public void a_connection_use_carries_its_id_and_its_canonical_origin_which_the_base_address_does_not_spell()
    {
        Origin.TryParse("http://10.0.0.20", out var origin).ShouldBeTrue();
        var id = Guid.NewGuid();

        using var use = new ConnectionUse { ConnectionId = id, Origin = origin.ToString(), Http = new HttpClient { BaseAddress = new Uri(origin.ToString()) } };

        use.ConnectionId.ShouldBe(id);
        use.Origin.ShouldBe("http://10.0.0.20:80");
        use.Http.BaseAddress!.ToString().ShouldBe("http://10.0.0.20/");
    }

    [Theory]
    [InlineData("https://api.catalog.example/session", true)] // the control
    [InlineData("http://api.catalog.example/session", false)]
    [InlineData("https://api.catalog.example:8443/session", false)]
    [InlineData("https://api.catalog.example.evil.example/session", false)]
    [InlineData("https://evil.example/session", false)]
    public async Task a_catalog_kinds_token_goes_only_to_its_hosts_over_https_on_443(string url, bool reaches)
    {
        var below = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var http = ConnectionAccess.SignedClient(new CatalogKind(), Token, [OriginOf("https://api.catalog.example")], [], below);

        // A request that asks for HTTP/2: a connection carries one request at a time, so it goes as HTTP/1.1 exactly.
        using var request = new HttpRequestMessage(HttpMethod.Get, url) { Version = HttpVersion.Version20 };
        var sending = http.SendAsync(request);

        if (reaches)
        {
            (await sending).StatusCode.ShouldBe(HttpStatusCode.OK);
            below.Seen.ShouldBe([$"{url} Bearer {Token}"]);
            below.Versions.ShouldBe(["1.1 RequestVersionExact"]);
            return;
        }
        (await Should.ThrowAsync<ConnectionRefusedException>(sending)).Message.ShouldNotContain(Token);
        below.Seen.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Host", "evil.example:1:2:3")]          // does not parse as a host, so the typed Host reads null
    [InlineData("Host", "evil.example, other.example")] // two values
    [InlineData("Authorization", "garbage,, \"x")]      // does not parse as a credential
    [InlineData("Proxy-Authorization", "")]             // empty
    public async Task a_header_the_tool_sets_without_validation_is_refused_by_its_name(string name, string value)
    {
        // A header added without validation that does not parse reads as null from its typed property; the name is what is refused.
        var below = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var http = ConnectionAccess.SignedClient(new CatalogKind(), Token, [OriginOf("https://api.catalog.example")], [], below);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.catalog.example/session");
        request.Headers.TryAddWithoutValidation(name, value).ShouldBeTrue();

        await Should.ThrowAsync<ConnectionRefusedException>(() => http.SendAsync(request));

        below.Seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_destination_listed_for_one_use_does_not_apply_to_a_later_use()
    {
        // One transport, as the host holds it. A use whose org lists 192.168.1.41:8123, then a use of another org that does not list it.
        var dials = new List<string>();
        var connector = new GuardedConnector(new MapResolver(), new HashSet<string>(),
            (endpoint, _) => { dials.Add(endpoint.ToString()); return ValueTask.FromResult<Stream>(new MemoryStream()); }, GuardFloor.None);
        var transport = new GuardedConnectionTransport(connector);
        using (var listed = new HttpMessageInvoker(transport.Create([new ApprovedDestination("192.168.1.41", 8123, [IPAddress.Parse("192.168.1.41")])])))
            await Should.ThrowAsync<HttpRequestException>(() => listed.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://192.168.1.41:8123/"), CancellationToken.None));
        dials.Distinct().ShouldBe(["192.168.1.41:8123"], "the control: the first use reaches its listed destination");
        dials.Clear();

        using var unlisted = new HttpMessageInvoker(transport.Create([]));
        var e = await Should.ThrowAsync<HttpRequestException>(() => unlisted.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://192.168.1.41:8123/"), CancellationToken.None));

        e.InnerException.ShouldBeOfType<FetchRefusedException>();
        dials.ShouldBeEmpty();
    }

    [Theory]
    // How the answer is framed; how the tool reads it; its size; whether it is refused. Through the production handler, which decompresses.
    [InlineData("without a length", "buffered", Over, true)]
    [InlineData("without a length", "as a string", Over, true)]
    [InlineData("without a length", "as JSON", Over, true)]
    [InlineData("without a length", "headers first, then as a string", Over, true)]
    [InlineData("without a length", "as a stream", Over, true)]
    [InlineData("gzip", "as a stream", Over, true)]                     // counted as it expands
    [InlineData("with its length", "as a stream", Over, true)]          // refused at the headers
    [InlineData("gzip", "as a stream", ConnectionAccess.MaxResponseBytes, false)] // the control: exactly 5 MB, read whole
    public async Task an_answer_is_read_to_5_mb_however_the_tool_reads_it(string framing, string read, int size, bool refused)
    {
        using var http = ConnectionAccess.SignedClient(new AddressKind(), Token, [OriginOf("http://192.168.1.40:8123")],
            [new ApprovedDestination("192.168.1.40", 8123, [IPAddress.Parse("192.168.1.40")])], CannedTransport(Answer(framing, size)));

        var reading = ReadAsync(http, read);

        if (!refused)
        {
            (await reading).ShouldBe(size);
            return;
        }
        (await Should.ThrowAsync<ConnectionFailedException>(reading)).Message.ShouldBe("The request to 192.168.1.40 failed (its answer is over 5 MB).");
    }

    [Theory]
    // The connection's origin; what its name answers now; the sentence, or that the request failed.
    [InlineData("https://ha.example.com:8123", "192.168.1.20", "never")]  // this server's own machine: on the floor
    [InlineData("https://ha.example.com:8123", "192.168.1.50", "again")]  // the control: a network address no entry lists now
    [InlineData("https://ha.example.com:8123", "", "failed")]             // no address at all: a failure, which may pass
    public async Task a_refusal_below_says_whether_connecting_again_helps(string origin, string answers, string says)
    {
        var connector = new GuardedConnector(new MapResolver(("ha.example.com", answers)), new HashSet<string>(),
            (_, _) => throw new InvalidOperationException("nothing is dialled"), new GuardFloor([], new HashSet<IPAddress> { IPAddress.Parse("192.168.1.20") }));
        using var http = ConnectionAccess.SignedClient(new AddressKind(), Token, [OriginOf(origin)], [], new GuardedConnectionTransport(connector));

        var sending = http.GetAsync("api/states");

        if (says == "failed")
        {
            (await Should.ThrowAsync<ConnectionFailedException>(sending)).Message.ShouldBe("The request to ha.example.com failed (HttpRequestException).");
            return;
        }
        (await Should.ThrowAsync<ConnectionNotAllowedException>(sending)).Message.ShouldBe(says == "never"
            ? "ha.example.com:8123 is not an address Meshstead may reach from this server. Connecting Address service again won't help."
            : "Meshstead may not reach ha.example.com:8123 now: its address changed or an admin removed it. Connect Address service again.");
    }

    [Fact]
    public void a_tool_calls_turn_is_set_once()
    {
        var call = new ToolCallScope();
        var turn = new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), [], "jules", Guid.NewGuid(), []).ToContext();
        call.Context = turn;

        Should.Throw<InvalidOperationException>(() => call.Context = turn with { Speaker = new PersonId(Guid.NewGuid()) });

        call.Context.ShouldBeSameAs(turn);
    }

    [Fact]
    public async Task a_plain_http_origin_is_sent_to_only_as_an_internal_destination()
    {
        // As a candidate the secret card checks would be, were it given no destination: plain http goes only to a listed address.
        var below = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var http = ConnectionAccess.SignedClient(new AddressKind(), Token, [OriginOf("http://192.168.1.40:8123")], [], below);

        await Should.ThrowAsync<ConnectionRefusedException>(() => http.GetAsync("api/states"));

        below.Seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failure_below_says_nothing_of_the_request()
    {
        // A failure whose words hold the token, as a careless layer below might put it.
        var below = new StubTransport((_, _) => throw new HttpRequestException($"sending Bearer {Token} failed", new SocketException()));
        using var http = ConnectionAccess.SignedClient(new AddressKind(), Token, [OriginOf("http://192.168.1.40:8123")],
            [new ApprovedDestination("192.168.1.40", 8123, [IPAddress.Parse("192.168.1.40")])], below);

        var e = await Should.ThrowAsync<ConnectionFailedException>(() => http.GetAsync("api/states"));

        e.Message.ShouldBe("The request to 192.168.1.40 failed (HttpRequestException).");
        e.InnerException.ShouldBeNull();
        e.ToString().ShouldNotContain(Token);
        below.Seen.ShouldBe([$"http://192.168.1.40:8123/api/states Bearer {Token}"]);
    }

    [Theory]
    [InlineData(true)]  // the caller gives up: a cancellation, for the caller to answer
    [InlineData(false)] // something below gives up on its own (a connect timeout): a failure, answered like any other
    public async Task a_cancelled_send_stays_a_cancellation_and_a_timeout_below_is_a_failure(bool callerCancels)
    {
        using var cts = new CancellationTokenSource();
        var below = new StubTransport(async (_, ct) =>
        {
            if (callerCancels) await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
            throw new TaskCanceledException("gave up on its own");
        });
        using var http = ConnectionAccess.SignedClient(new CatalogKind(), Token, [OriginOf("https://api.catalog.example")], [], below);

        var sending = http.GetAsync("https://api.catalog.example/session", cts.Token);

        if (callerCancels) await Should.ThrowAsync<OperationCanceledException>(sending);
        else (await Should.ThrowAsync<ConnectionFailedException>(sending)).Message.ShouldBe("The request to api.catalog.example failed (TaskCanceledException).");
    }

    [Fact]
    public void the_registered_transport_is_guarded_follows_no_redirects_and_reuses_no_connection()
    {
        using var provider = Tools(new OneAnswer("192.168.1.50"));

        var transport = provider.GetRequiredService<IConnectionTransport>().ShouldBeOfType<GuardedConnectionTransport>();
        using var handler = transport.Create([]).ShouldBeOfType<SocketsHttpHandler>();

        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.UseProxy.ShouldBeFalse();
        handler.UseCookies.ShouldBeFalse();
        handler.PooledConnectionLifetime.ShouldBe(TimeSpan.Zero);
        handler.SslOptions.RemoteCertificateValidationCallback.ShouldBeNull();
        handler.ConnectCallback.ShouldNotBeNull();
        // web_fetch keeps a transport of its own, which no connection's destination reaches.
        provider.GetServices<IWebFetchTransport>().ShouldHaveSingleItem().ShouldBeOfType<WebFetchTransport>();
    }

    [Fact]
    public async Task the_registered_transport_refuses_a_catalog_host_that_answers_an_address_on_the_local_network()
    {
        // Refused before any dial: nothing on this machine or its network is reached, whatever the name answers.
        using var provider = Tools(new OneAnswer("192.168.1.50"));
        using var http = ConnectionAccess.SignedClient(new CatalogKind(), Token, [OriginOf("https://api.catalog.example")], [],
            provider.GetRequiredService<IConnectionTransport>());

        var e = await Should.ThrowAsync<ConnectionNotAllowedException>(() => http.GetAsync("https://api.catalog.example/session"));

        // And connecting again would not change what the name answers, so the sentence does not say to.
        e.Message.ShouldBe("api.catalog.example:443 is not an address Meshstead may reach from this server. Connecting Catalog service again won't help.");
    }

    [Theory]
    [InlineData("http://ha.lan:8123/", "192.168.1.40:8123")]          // the use's destination: at its pinned address
    [InlineData("http://public.example:8123/", "93.184.216.34:8123")] // anything else: by the public rules, never under the destination
    public async Task the_transport_applies_a_destination_only_to_its_own_host_and_port(string url, string dialled)
    {
        var dials = new List<string>();
        var connector = new GuardedConnector(new MapResolver(("ha.lan", "192.168.1.40"), ("public.example", "93.184.216.34")), new HashSet<string>(),
            (endpoint, _) => { dials.Add(endpoint.ToString()); return ValueTask.FromResult<Stream>(new MemoryStream()); }, GuardFloor.None);
        using var invoker = new HttpMessageInvoker(GuardedConnectionTransport.CreateHandler(connector,
            [new ApprovedDestination("ha.lan", 8123, [IPAddress.Parse("192.168.1.40")])]));

        // The dial gives an empty stream, so no answer comes (the handler tries a new connection a few times): only where it dialled matters.
        await Should.ThrowAsync<HttpRequestException>(() => invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), CancellationToken.None));

        dials.Distinct().ShouldBe([dialled]);
    }

    private const int Over = 6 * 1024 * 1024;

    private static Origin OriginOf(string text)
    {
        Origin.TryParse(text, out var origin).ShouldBeTrue(text);
        return origin;
    }

    /// <summary>An HTTP/1.1 answer whose body is a JSON string of exactly <paramref name="size"/> bytes, framed as the row says.</summary>
    private static byte[] Answer(string framing, int size)
    {
        var body = new byte[size];
        Array.Fill(body, (byte)'a');
        body[0] = body[^1] = (byte)'"';
        if (framing == "gzip")
        {
            using var packed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(body);
            body = packed.ToArray();
        }
        var head = framing switch
        {
            "without a length" => "Connection: close\r\n",
            "with its length" => $"Content-Length: {body.Length}\r\n",
            "gzip" => $"Content-Encoding: gzip\r\nContent-Length: {body.Length}\r\n",
            _ => throw new ArgumentOutOfRangeException(nameof(framing), framing, "no such framing"),
        };
        return [.. System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n{head}\r\n"), .. body];
    }

    /// <summary>The bytes the tool read, by the row's read path.</summary>
    private static async Task<long> ReadAsync(HttpClient http, string read)
    {
        switch (read)
        {
            case "buffered":
            {
                using var response = await http.GetAsync("api/states");
                return (await response.Content.ReadAsByteArrayAsync()).Length;
            }
            case "as a string": return (await http.GetStringAsync("api/states")).Length;
            case "as JSON": return (await System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<string>(http, "api/states"))!.Length + 2;
            case "headers first, then as a string":
            {
                using var response = await http.GetAsync("api/states", HttpCompletionOption.ResponseHeadersRead);
                return (await response.Content.ReadAsStringAsync()).Length;
            }
            case "as a stream":
            {
                await using var stream = await http.GetStreamAsync("api/states");
                var counted = new MemoryStream();
                await stream.CopyToAsync(counted);
                return counted.Length;
            }
            default: throw new ArgumentOutOfRangeException(nameof(read), read, "no such read");
        }
    }

    /// <summary>The production transport, whose every dial is a connection that answers <paramref name="answer"/>: nothing leaves the process.</summary>
    private static GuardedConnectionTransport CannedTransport(byte[] answer) =>
        new(new GuardedConnector(new MapResolver(), new HashSet<string>(),
            (_, _) => ValueTask.FromResult<Stream>(new CannedConnection(answer)), GuardFloor.None));

    /// <summary>A connection that reads as <paramref name="answer"/> and takes whatever is written to it.</summary>
    private sealed class CannedConnection(byte[] answer) : Stream
    {
        private readonly MemoryStream _answer = new(answer, writable: false);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _answer.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(_answer.Read(buffer.Span));
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static ServiceProvider Tools(IHostResolver resolver)
    {
        var config = new ConfigurationBuilder().Build();
        return new ServiceCollection().AddSingleton<IConfiguration>(config).AddSingleton(resolver).AddMeshsteadTools(config).BuildServiceProvider();
    }

    /// <summary>Each name answers its one address (or none, for an empty one); any other is not found.</summary>
    private sealed class MapResolver(params (string Host, string Address)[] answers) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            answers.FirstOrDefault(a => a.Host == host) is { Address: { } address }
                ? Task.FromResult(address.Length == 0 ? [] : new[] { IPAddress.Parse(address) })
                : throw new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>Every name answers one address.</summary>
    private sealed class OneAnswer(string address) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(new[] { IPAddress.Parse(address) });
    }

    /// <summary>A transport whose handler answers with <paramref name="send"/> and records each request it is given, with its Authorization.</summary>
    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : IConnectionTransport
    {
        public List<string> Seen { get; } = [];
        public List<string> Versions { get; } = [];

        public HttpMessageHandler Create(IReadOnlyList<ApprovedDestination> destinations) => new Handler(this, send);

        private sealed class Handler(StubTransport transport, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                transport.Seen.Add($"{request.RequestUri} {request.Headers.Authorization}");
                transport.Versions.Add($"{request.Version} {request.VersionPolicy}");
                return send(request, ct);
            }
        }
    }

    private sealed class CatalogKind : IConnectionKind
    {
        public string Id => "test_catalog";
        public string DisplayName => "Catalog service";
        public string SecretLabel => "API token";
        public string SecretHelp => "Make a token in the service.";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => ["api.catalog.example"];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => Task.FromResult(new ConnectionCheck("x", null));
    }

    private sealed class AddressKind : IConnectionKind
    {
        public string Id => "test_address";
        public string DisplayName => "Address service";
        public string SecretLabel => "Access token";
        public string SecretHelp => "Make a token in the service.";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => [];
        public string? AddressLabel => "Address";
        public string? AddressHelp => "Where you open it.";
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => Task.FromResult(new ConnectionCheck("Home", null));
    }
}
