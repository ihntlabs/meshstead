using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The broker's API route (gh in the workspace, Task 4), through the real gate and a fake upstream: a connection admitted for an API host
/// carries exactly one checked request, signed with Bearer under the window gate, immediately before its one send. The workspace's own
/// credential is never forwarded, a refusal reaches no upstream, a second request on the connection is never sent, a cut ends the
/// exchange, and no form of the token is in an answer, a record, a log or a printed object.
/// </summary>
public sealed class ApiBrokerTests
{
    private const string GitHost = "git.broker.test";
    private const string ApiHost = "api.broker.test";
    private const string UploadsHost = "uploads.broker.test";
    private const string Account = "octocat";
    private const string Secret = "api-broker-secret-0123456789abcd";
    private static readonly ApiKind Kind = new();
    private static readonly string Basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Account}:{Secret}"));

    private readonly Egress.RecordingLogger<EgressWindows> _log = new();
    private readonly Egress.StubGitUpstream _upstream = new();
    private readonly Guid _id = Guid.NewGuid();

    private EgressWindows Gate() => new(new Egress.Policies { Policy = new(OrgOn: true) }, null, _log, null, new GitProviderCatalog([Kind]));

    private Task<EgressWindow> WindowAsync(EgressWindows gate) =>
        gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([new(new(Kind.Id, GitHost), Kind, _id, new GitConnectionLease(Kind, _id, Account, Secret),
                [ApiHost, UploadsHost])]), CancellationToken.None);

    private static EgressConnection Admit(EgressWindows gate)
    {
        var connection = gate.Register(Egress.EgressHarness.Person);
        connection.Admit(EgressKind.Http, ApiHost, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        return connection;
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.ASCII, "application/json") };

    /// <summary>One exchange: <paramref name="sent"/> from the workspace, then its answer to the end.</summary>
    private async Task<string> ExchangeAsync(EgressConnection connection, params string[] sent)
    {
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = new GitHttpBroker(_upstream, TimeProvider.System).ServeAsync(pair.Served, connection, TimeSpan.FromMinutes(1), CancellationToken.None);
        foreach (var part in sent) await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes(part));
        pair.PeerDone();
        var answer = await ReadToEndAsync(pair.Peer);
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        return answer;
    }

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

    private static string Get(string path, string headers = "") => $"GET {path} HTTP/1.1\r\nHost: {ApiHost}\r\n{headers}\r\n";

    private static string ExpectedRefusal(string status, string sentence) =>
        $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n" +
        $"Content-Length: {Encoding.ASCII.GetByteCount(sentence + "\n")}\r\nConnection: close\r\n\r\n{sentence}\n";

    private void NoFormOfTheTokenIsIn(string what, params string?[] surfaces)
    {
        foreach (var surface in surfaces)
        {
            if (surface is null) continue;
            foreach (var form in new[] { Secret, Basic, $"Bearer {Secret}", $"{Account}:{Secret}", Convert.ToBase64String(Encoding.ASCII.GetBytes(Secret)) })
                surface.ShouldNotContain(form, Case.Sensitive, what);
        }
    }

    // ---------------------------------------------------------------- Signed

    [Fact]
    public async Task an_api_request_is_signed_with_bearer_and_the_workspaces_credential_is_never_forwarded()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        _upstream.Answer(Json("""{"login":"octocat"}"""));
        const string headers = "Authorization: token meshstead-placeholder\r\nAccept: application/json\r\n";

        var answer = await ExchangeAsync(connection, Get("/user?per_page=1", headers));

        var seen = _upstream.Requests.ShouldHaveSingleItem();
        seen.Method.ShouldBe("GET");
        seen.Uri.ShouldBe($"https://{ApiHost}/user?per_page=1");
        seen.Version.ShouldBe(HttpVersion.Version11);
        seen.VersionPolicy.ShouldBe(HttpVersionPolicy.RequestVersionExact);
        seen.Authorization.ShouldBe($"Bearer {Secret}");
        seen.Headers.ShouldNotContain(h => h.Contains("placeholder", StringComparison.Ordinal));
        answer.ShouldBe("HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=us-ascii\r\nContent-Length: 19\r\nConnection: close\r\n\r\n{\"login\":\"octocat\"}");
        window.Record.Rows.ShouldHaveSingleItem().Verdict.ShouldBe(EgressAnswer.Ok);
        NoFormOfTheTokenIsIn("the answer", answer);
    }

    [Fact]
    public async Task a_chunked_post_reaches_the_upstream_whole()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        string? body = null;
        _upstream.Answer(async (request, ct) =>
        {
            body = await request.Content!.ReadAsStringAsync(ct);
            return Json("{}", HttpStatusCode.Created);
        });

        var answer = await ExchangeAsync(connection,
            $"POST /repos/o/r/pulls HTTP/1.1\r\nHost: {ApiHost}\r\nTransfer-Encoding: chunked\r\n\r\n", "5\r\n{\"a\":\r\n", "2\r\n1}\r\n0\r\n\r\n");

        body.ShouldBe("{\"a\":1}");
        answer.ShouldStartWith("HTTP/1.1 201 Created\r\n");
    }

    // ---------------------------------------------------------------- Refused

    [Theory]
    [InlineData("another host in Host", "GET /user HTTP/1.1\r\nHost: evil.example.com\r\n\r\n")]
    [InlineData("a cookie", "GET /user HTTP/1.1\r\nHost: api.broker.test\r\nCookie: a=b\r\n\r\n")]
    public async Task a_refused_request_is_a_fixed_403_recorded_as_api_refused_and_reaches_no_upstream(string situation, string sent)
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);

        var answer = await ExchangeAsync(connection, sent);

        answer.ShouldBe(ExpectedRefusal("403 Forbidden", ApiRequest.Refused), situation);
        _upstream.Requests.ShouldBeEmpty(situation);
        window.Record.Rows.ShouldHaveSingleItem().Verdict.ShouldBe(EgressAnswer.No(EgressRefusal.ApiRefused), situation);
        window.Record.GitUses.ShouldBeEmpty(situation);
    }

    [Fact]
    public async Task a_connection_revoked_as_its_head_was_read_is_told_where_to_reconnect()
    {
        // The revocation takes the admission away between the head and its rules: it is the credential's own refusal, not a bad request.
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        connection.ClearGitLocked();

        var answer = await ExchangeAsync(connection, Get("/user"));

        answer.ShouldBe(ExpectedRefusal("502 Bad Gateway", "git credentials are unavailable; reconnect in Settings > Connections"));
        _upstream.Requests.ShouldBeEmpty();
        window.Record.Rows.ShouldHaveSingleItem().Verdict.ShouldBe(EgressAnswer.No(EgressRefusal.GitUnavailable));
    }

    // ---------------------------------------------------------------- One request, one record

    [Fact]
    public async Task a_pipelined_second_request_gets_no_upstream_send()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        _upstream.Answer(async (request, ct) =>
        {
            await request.Content!.ReadAsStringAsync(ct);
            return Json("{}");
        });

        var answer = await ExchangeAsync(connection,
            $"POST /x HTTP/1.1\r\nHost: {ApiHost}\r\nContent-Length: 2\r\n\r\n{{}}GET /second HTTP/1.1\r\nHost: {ApiHost}\r\n\r\n", Get("/third"));

        _upstream.Sends.ShouldBe(1);
        answer.Split("HTTP/1.1 ").Length.ShouldBe(2);
        window.Record.GitUses.ShouldHaveSingleItem().Requests.ShouldBe(1);
    }

    [Fact]
    public async Task a_signed_request_is_counted_once_by_its_operation_and_nothing_else_of_it_is_kept()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        _upstream.Answer(Json("{}"));

        await ExchangeAsync(connection, $"GET /repos/Octo/Hello/pulls?q=marker-query HTTP/1.1\r\nHost: {ApiHost}\r\nX-Marker: marker-header\r\n\r\n");

        window.Record.GitUses.ShouldBe([new GitUse(Kind.Id, _id, Account, "octo/hello", GitOperation.ApiRead, 1)]);
        var kept = JsonSerializer.Serialize(window.Record) + window.Record;
        kept.ShouldNotContain("marker");
        kept.ShouldNotContain("pulls");
    }

    // ---------------------------------------------------------------- Cut

    [Fact]
    public async Task a_cut_mid_stream_ends_the_exchange_incomplete()
    {
        var gate = Gate();
        var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new FirstThenWaits("first part"u8.ToArray())) };
        answer.Content.Headers.ContentLength = 1000;
        _upstream.Answer(answer);
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = new GitHttpBroker(_upstream, TimeProvider.System).ServeAsync(pair.Served, connection, TimeSpan.FromMinutes(1), CancellationToken.None);
        await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes(Get("/x")));
        var seen = new StringBuilder();
        var buffer = new byte[4096];
        while (!seen.ToString().EndsWith("first part", StringComparison.Ordinal))
        {
            var read = await pair.Peer.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            read.ShouldBeGreaterThan(0, $"the answer ended before its first part: {seen}");
            seen.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        gate.CutConnection(_id);

        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        (await ReadToEndAsync(pair.Peer)).ShouldBe("");
        window.Dispose();
    }

    // ---------------------------------------------------------------- The token

    [Fact]
    public async Task no_form_of_the_token_is_in_an_answer_a_log_a_record_or_a_printed_object()
    {
        var gate = Gate();
        var window = await WindowAsync(gate);
        var answers = new List<string>();
        foreach (var sent in new[] { Get("/user"), Get("/a/../b"), Get("/repos/o/r") })
        {
            using var connection = Admit(gate);
            _upstream.Answer(Json("{}"));
            answers.Add(await ExchangeAsync(connection, sent));
            answers.Add(connection.ToString()!);
            answers.Add(connection.Git?.ToString() ?? "");
        }
        _upstream.Answer((_, _) => throw new HttpRequestException($"failed with Bearer {Secret}"));
        using (var connection = Admit(gate)) answers.Add(await ExchangeAsync(connection, Get("/broken")));
        ApiRequest.TryCreate(new GitRequestHead("GET", "/user", "HTTP/1.1", [new("Host", ApiHost)], default), Stream.Null, ApiHost, out var target, out _);
        answers.Add(target!.ToString());
        // The broker's own holders of a signed request: nothing prints them, and their printed form would hold nothing if something did.
        using var signed = new HttpRequestMessage(HttpMethod.Get, $"https://{ApiHost}/user");
        new GitConnectionLease(Kind, _id, Account, Secret).SignBearer(signed).ShouldBeTrue();
        signed.ToString().ShouldContain(Secret, Case.Sensitive, "control: a signed request prints its credential");
        answers.Add(new GitHttpBroker.Classified(signed, signed.RequestUri!, null, GitOperation.ApiRead, false, null).ToString()!);
        answers.Add(new GitHttpBroker.Answer(new HttpResponseMessage { RequestMessage = signed }, signed.RequestUri!, null, null, signed).ToString()!);

        var record = window.Record;
        window.Dispose();

        NoFormOfTheTokenIsIn("an answer or a printed object", [.. answers]);
        NoFormOfTheTokenIsIn("the record", record.ToString(), JsonSerializer.Serialize(record), NetworkLine.Of(record));
        _log.Texts().ShouldNotBeEmpty();
        NoFormOfTheTokenIsIn("the log", [.. _log.Texts()]);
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
        public IReadOnlyList<string> Hosts => [ApiBrokerTests.GitHost, ApiHost, UploadsHost];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => ApiBrokerTests.GitHost;
        public string HttpsRemotePrefix => $"https://{ApiBrokerTests.GitHost}/";
        public IReadOnlyList<string> ApiHosts => [ApiHost, UploadsHost];
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }
}
