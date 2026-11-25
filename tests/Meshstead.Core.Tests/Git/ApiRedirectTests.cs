using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The redirects of an API download (gh in the workspace, Task 5), through the real gate, the real dialer and its floor: the broker follows
/// up to three for a GET or a HEAD, each hop a connection of the workspace of its own. A hop to a host that is not signed carries no
/// credential and no workspace header but three, and passes the ordinary egress decision; one to a signed host is checked, admitted and
/// signed afresh, unless the chain has left the signed hosts. A hop counts for its own request's commands alone and dies with it. A hop that may not be made is one fixed 502 with nothing sent, every hop leaves its row, and the command's end cuts the
/// download.
/// </summary>
public sealed class ApiRedirectTests
{
    private const string GitHost = "git.hop.test";
    private const string ApiHost = "api.hop.test";
    private const string UploadsHost = "uploads.hop.test";
    private const string LogsHost = "logs.hop.test";
    private const string Account = "octocat";
    private const string Secret = "hop-secret-0123456789abcd";
    private static readonly ApiKind Kind = new();

    private static HttpResponseMessage Redirect(int status, params string[] locations)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent([]) };
        foreach (var location in locations) response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    // ---------------------------------------------------------------- Followed

    [Fact]
    public async Task the_workspace_gets_the_final_answer_and_never_sees_a_location()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x?sig=a%2Bb"));
        rig.Hops.Answer(LogsHost, _ => Text("the log"));

        var answer = await rig.ExchangeAsync("GET", "/repos/o/r/actions/jobs/1/logs");

        answer.ShouldStartWith("HTTP/1.1 200 OK\r\n");
        answer.ShouldNotContain("Location");
        answer.ShouldEndWith("\r\n\r\nthe log");
        var hop = rig.Hops.Seen.ShouldHaveSingleItem();
        (hop.Method, hop.Uri).ShouldBe(("GET", $"https://{LogsHost}/x?sig=a%2Bb"));
        rig.Upstream.Requests.ShouldHaveSingleItem().Authorization.ShouldBe($"Bearer {Secret}");
        window.Record.GitUses.ShouldHaveSingleItem().Requests.ShouldBe(1);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task three_hops_pass_and_a_fourth_is_refused(int redirects, bool passes)
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/1"));
        for (var i = 2; i <= redirects; i++)
        {
            var next = i;
            rig.Hops.Answer(LogsHost, _ => Redirect(302, $"https://{LogsHost}/{next}"));
        }
        rig.Hops.Answer(LogsHost, _ => Text("the log"));

        var answer = await rig.ExchangeAsync("GET", "/x");

        if (passes) answer.ShouldEndWith("\r\n\r\nthe log");
        else answer.ShouldBe(BadGateway);
        rig.Hops.Seen.Count.ShouldBe(3);
    }

    [Fact]
    public async Task another_methods_redirect_comes_back_unfollowed()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(307, $"https://{LogsHost}/x"));

        var answer = await rig.ExchangeAsync("POST", "/x", "Content-Length: 0\r\n");

        answer.ShouldStartWith("HTTP/1.1 307 ");
        answer.ShouldContain($"\r\nLocation: https://{LogsHost}/x\r\n");
        rig.Hops.Seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_hop_to_a_host_that_is_not_signed_carries_no_credential_and_three_workspace_headers()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.Answer(LogsHost, _ => Text("ok"));

        var answer = await rig.ExchangeAsync("GET", "/x",
            "Accept: application/zip\r\nAccept-Encoding: gzip\r\nRange: bytes=0-9\r\nAuthorization: token workspace\r\nUser-Agent: gh\r\nReferer: https://x.test/\r\n" +
            "X-GitHub-Api-Version: 2022-11-28\r\nIf-None-Match: \"a\"\r\nContent-Type: text/plain\r\n");

        answer.ShouldEndWith("ok");
        rig.Hops.Seen.ShouldHaveSingleItem().Headers.ShouldBe(["Accept-Encoding: gzip", "Accept: application/zip", "Range: bytes=0-9"]);
        rig.Upstream.Sends.ShouldBe(1);
    }

    [Fact]
    public async Task a_hop_to_a_signed_host_is_checked_admitted_and_signed_afresh_with_the_workspaces_own_headers()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(301, $"https://{UploadsHost}/repos/O/R/x?y=%2f"));
        rig.Upstream.Answer(Text("there"));

        var answer = await rig.ExchangeAsync("GET", "/repos/o/r/x", "Accept: a/b\r\nX-GitHub-Api-Version: 2022-11-28\r\nAuthorization: token workspace\r\n");

        answer.ShouldEndWith("there");
        rig.Hops.Seen.ShouldBeEmpty();
        rig.Upstream.Requests.Count.ShouldBe(2);
        var second = rig.Upstream.Requests[1];
        second.Uri.ShouldBe($"https://{UploadsHost}/repos/O/R/x?y=%2f");
        second.Authorization.ShouldBe($"Bearer {Secret}");
        second.Headers.ShouldContain("X-GitHub-Api-Version: 2022-11-28");
        second.Headers.ShouldContain("Accept: a/b");
        window.Record.GitUses.ShouldBe([new GitUse(Kind.Id, rig.Id, Account, "o/r", GitOperation.ApiRead, 2)]);
    }

    [Fact]
    public async Task a_hop_never_signs_with_the_credential_of_a_command_that_opened_after_its_own_ended()
    {
        // Another person's command opens in the same workspace, and this one's ends, between the answer and the hop.
        await using var rig = new Rig();
        var mine = await rig.WindowAsync();
        EgressWindow? theirs = null;
        rig.Upstream.Answer(async (_, _) =>
        {
            theirs = await rig.WindowAsync(Guid.NewGuid());
            mine.Dispose();
            return Redirect(302, $"https://{UploadsHost}/repos/o/r/x");
        });
        rig.Upstream.Answer(Text("signed as someone else"));

        await rig.ExchangeAsync("GET", "/x");

        rig.Upstream.Sends.ShouldBe(1, "a second request was sent");
        theirs!.Record.GitUses.ShouldBeEmpty("another person's command was recorded as having used their credential");
        theirs.Record.Rows.ShouldBeEmpty("another person's command was given the hop's row");
        theirs.Dispose();
    }

    [Fact]
    public async Task a_hop_whose_own_request_was_cut_is_never_made()
    {
        await using var rig = new Rig();
        var window = await rig.WindowAsync();
        rig.Upstream.Answer((_, _) =>
        {
            rig.Windows.CutConnection(rig.Id);
            return Task.FromResult(Redirect(302, $"https://{UploadsHost}/x"));
        });
        rig.Upstream.Answer(Text("never"));

        // Ended unanswered, as any exchange that was cut is, with no row for a hop that never was.
        (await rig.ExchangeAsync("GET", "/x")).ShouldBe("");

        rig.Upstream.Sends.ShouldBe(1);
        rig.Hops.Seen.ShouldBeEmpty();
        rig.Dial.Calls.ShouldBeEmpty();
        window.Record.Rows.ShouldHaveSingleItem().Host.ShouldBe(ApiHost);
        window.Record.GitUses.Sum(u => u.Requests).ShouldBe(1);
        window.Dispose();
    }

    [Fact]
    public async Task a_chain_that_left_the_signed_hosts_is_never_signed_again()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.Answer(LogsHost, _ => Redirect(302, $"https://{ApiHost}/back"));
        rig.Upstream.Answer(Text("signed again"));

        (await rig.ExchangeAsync("GET", "/x")).ShouldBe(BadGateway);

        rig.Upstream.Sends.ShouldBe(1);
        rig.Hops.Seen.ShouldHaveSingleItem();
        window.Record.GitUses.ShouldHaveSingleItem().Requests.ShouldBe(1);
    }

    // ---------------------------------------------------------------- Refused

    [Theory]
    [InlineData("plain http", $"http://{LogsHost}/x")]
    [InlineData("another port", $"https://{LogsHost}:8443/x")]
    [InlineData("a private address", "https://lan.hop.test/x")]
    public async Task a_hop_that_may_not_be_made_is_a_fixed_502_and_nothing_is_sent(string situation, string location)
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, location));

        var answer = await rig.ExchangeAsync("GET", "/x");

        answer.ShouldBe(BadGateway, situation);
        rig.Upstream.Sends.ShouldBe(1, situation);
        rig.Hops.Seen.ShouldBeEmpty(situation);
        rig.Dial.Calls.ShouldBeEmpty(situation);
    }

    // ---------------------------------------------------------------- Cut

    [Fact]
    public async Task a_cut_mid_download_ends_it_incomplete_and_the_hop_is_gone()
    {
        await using var rig = new Rig();
        var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.Answer(LogsHost, _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new FirstThenWaits("first part"u8.ToArray())) };
            response.Content.Headers.ContentLength = 1000;
            return response;
        });
        using var connection = rig.Admit();
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = rig.ServeAsync(pair.Served, connection);
        await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes($"GET /x HTTP/1.1\r\nHost: {ApiHost}\r\n\r\n"));
        var seen = new StringBuilder();
        var buffer = new byte[4096];
        while (!seen.ToString().EndsWith("first part", StringComparison.Ordinal))
        {
            var read = await pair.Peer.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            read.ShouldBeGreaterThan(0, $"the answer ended before its first part: {seen}");
            seen.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
        var hop = rig.Hops.Made.ShouldHaveSingleItem();
        hop.Stage.ShouldBe(EgressWindows.Stage.Open);

        rig.Windows.CutConnection(rig.Id);

        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        (await ReadToEndAsync(pair.Peer)).ShouldBe("");
        hop.Stage.ShouldBe(EgressWindows.Stage.Ended);
        rig.Hops.Closed.ShouldBe(1);
        window.Dispose();
    }

    // ---------------------------------------------------------------- Mechanics

    private static readonly string BadGateway =
        "HTTP/1.1 502 Bad Gateway\r\nContent-Type: text/plain; charset=utf-8\r\n" +
        $"Content-Length: {"the provider's redirect could not be followed\n".Length}\r\nConnection: close\r\n\r\nthe provider's redirect could not be followed\n";

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.ASCII) };

    private static async Task<string> ReadToEndAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // hang guard: the row's own gates decide
        var into = new MemoryStream();
        try
        {
            await stream.CopyToAsync(into, timeout.Token);
        }
        catch (IOException)
        {
            // A cut exchange closes how it closes; the bytes before the close are the evidence.
        }
        return Encoding.ASCII.GetString(into.ToArray());
    }

    /// <summary>The gate, the dialer and the broker, with a fake provider and fake hosts behind the hops' real dial.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public Rig()
        {
            var options = Options.Create(new EgressOptions { MaxOpenPerWorkspace = 64, AttemptBurst = 100, AttemptsPerSecond = 1 });
            foreach (var host in new[] { LogsHost, GitHost, UploadsHost, ApiHost }) Resolver.Seed(host, Egress.EgressHarness.Public);
            Resolver.Seed("lan.hop.test", IPAddress.Parse("192.168.1.5"));
            Windows = new EgressWindows(Policies, null, null, null, new GitProviderCatalog([Kind]));
            // A clock that does not move: an attempt taken is not given back while the row runs.
            Dialer = new EgressDialer(Resolver, Egress.EgressHarness.ComposeFloor, new EgressDial(Dial.DialAsync), options, new FixedTime());
            Hops = new StubHops(Dialer);
            _broker = new GitHttpBroker(Upstream, TimeProvider.System, Dialer, Hops);
            Dial.StartAsync().GetAwaiter().GetResult();
        }

        private readonly GitHttpBroker _broker;

        public Guid Id { get; } = Guid.NewGuid();
        public Egress.Policies Policies { get; } = new();
        public Egress.StrictResolver Resolver { get; } = new();
        public Egress.LoopbackDial Dial { get; } = new();
        public Egress.StubGitUpstream Upstream { get; } = new();
        public EgressWindows Windows { get; }
        public EgressDialer Dialer { get; }
        public StubHops Hops { get; }

        public Task<EgressWindow> WindowAsync(Guid? id = null)
        {
            var connection = id ?? Id;
            return Windows.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
                _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([new(new(Kind.Id, GitHost), Kind, connection,
                    new GitConnectionLease(Kind, connection, Account, id is null ? Secret : "another-persons-" + Secret), [ApiHost, UploadsHost])]), CancellationToken.None);
        }

        public EgressConnection Admit()
        {
            var connection = Windows.Register(Egress.EgressHarness.Person);
            connection.Admit(EgressKind.Http, ApiHost, 443, overRate: false, maxOpen: 64).ShouldBeNull();
            return connection;
        }

        public Task ServeAsync(Stream workspace, EgressConnection connection, TimeSpan? idle = null) =>
            _broker.ServeAsync(workspace, connection, idle ?? TimeSpan.FromMinutes(1), CancellationToken.None);

        public async Task<string> ExchangeAsync(string method, string path, string headers = "")
        {
            using var connection = Admit();
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(pair.Served, connection);
            await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: {ApiHost}\r\n{headers}\r\n"));
            pair.PeerDone();
            var answer = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
            return answer;
        }

        public ValueTask DisposeAsync() => Dial.DisposeAsync();
    }

    private sealed class FixedTime : TimeProvider
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddYears(50);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>
    /// The hops' hosts: each request dials through the real dialer, as the production transport's does, and is then answered from the host's
    /// queue in place of TLS. Nothing is recorded as seen unless the gate let the dial through.
    /// </summary>
    internal sealed class StubHops(EgressDialer dialer) : IApiHopTransport
    {
        public sealed record Request(string Method, string Uri, IReadOnlyList<string> Headers);

        private readonly Dictionary<string, Queue<Func<HttpRequestMessage, HttpResponseMessage>>> _answers = new(StringComparer.Ordinal);
        private int _closed;

        public List<Request> Seen { get; } = [];
        public List<EgressConnection> Made { get; } = [];

        /// <summary>The stop each hop was made with.</summary>
        public List<CancellationToken> Stopping { get; } = [];
        public int Closed => Volatile.Read(ref _closed);

        /// <summary>Each request fails before anything is dialled.</summary>
        public bool FailsBeforeDial { get; set; }

        /// <summary>Each request waits for its own cancellation in place of an answer.</summary>
        public bool Silent { get; set; }

        public void Answer(string host, Func<HttpRequestMessage, HttpResponseMessage> answer)
        {
            if (!_answers.TryGetValue(host, out var queue)) _answers[host] = queue = new();
            queue.Enqueue(answer);
        }

        public HttpMessageHandler Create(EgressConnection hop, CancellationToken stopping)
        {
            lock (Made)
            {
                Made.Add(hop);
                Stopping.Add(stopping);
            }
            return new Handler(this, hop, stopping);
        }

        private sealed class Handler(StubHops owner, EgressConnection hop, CancellationToken stopping) : HttpMessageHandler
        {
            private Stream? _upstream;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var uri = request.RequestUri!;
                if (owner.FailsBeforeDial) throw new HttpRequestException("before the dial");
                var (upstream, answer) = await owner.Dialer.DialAsync(hop, uri.IdnHost, uri.Port, stopping);
                if (upstream is null) throw new HttpRequestException($"refused: {answer.Refused}");
                _upstream = upstream;
                var headers = request.Headers.NonValidated.Concat(request.Content?.Headers.NonValidated.AsEnumerable() ?? [])
                    .SelectMany(h => h.Value.Select(v => $"{h.Key}: {v}")).Order(StringComparer.Ordinal).ToList();
                if (owner.Silent) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                lock (owner.Seen) owner.Seen.Add(new(request.Method.Method, uri.OriginalString, headers));
                return owner._answers[uri.Host].Dequeue()(request);
            }

            protected override void Dispose(bool disposing)
            {
                if (_upstream is not null)
                {
                    _upstream.Dispose();
                    _upstream = null;
                    Interlocked.Increment(ref owner._closed);
                }
                base.Dispose(disposing);
            }
        }

        private EgressDialer Dialer { get; } = dialer;
    }

    /// <summary>A body that gives its first bytes and then waits for as long as it is let.</summary>
    private sealed class FirstThenWaits(byte[] first) : Stream
    {
        private bool _given;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_given)
            {
                _given = true;
                first.CopyTo(buffer);
                return first.Length;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A Git provider that signs for two API hosts.</summary>
    private sealed class ApiKind : IGitConnectionKind
    {
        public string Id => "api-git";
        public string DisplayName => "";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => [ApiRedirectTests.GitHost, ApiHost, UploadsHost];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => ApiRedirectTests.GitHost;
        public string HttpsRemotePrefix => $"https://{ApiRedirectTests.GitHost}/";
        public IReadOnlyList<string> ApiHosts => [ApiHost, UploadsHost];
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }
}
