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

    private Task<EgressWindow> WindowAsync(EgressWindows gate, params string[] signs) =>
        gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([new(new(Kind.Id, GitHost), Kind, _id, new GitConnectionLease(Kind, _id, Account, Secret),
                signs.Length > 0 ? signs : [ApiHost, UploadsHost])]), CancellationToken.None);

    private static EgressConnection Admit(EgressWindows gate, string host = ApiHost)
    {
        var connection = gate.Register(Egress.EgressHarness.Person);
        connection.Admit(EgressKind.Http, host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_api_request_is_signed_with_bearer_and_the_workspaces_credential_is_never_forwarded(bool originForm)
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        _upstream.Answer(Json("""{"login":"octocat"}"""));
        const string headers = "Authorization: token meshstead-placeholder\r\nAccept: application/json\r\n";

        var answer = await ExchangeAsync(connection, originForm
            ? Get("/user?per_page=1", headers)
            : $"GET http://{ApiHost}:443/user?per_page=1 HTTP/1.1\r\nHost: {ApiHost}:443\r\n{headers}\r\n");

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

    [Fact]
    public async Task a_bodyless_delete_is_sent_and_its_204_answered()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        _upstream.Answer(new HttpResponseMessage(HttpStatusCode.NoContent));

        var answer = await ExchangeAsync(connection, $"DELETE /repos/o/r/git/refs/heads/x HTTP/1.1\r\nHost: {ApiHost}\r\n\r\n");

        _upstream.Requests.ShouldHaveSingleItem().Method.ShouldBe("DELETE");
        answer.ShouldBe("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n");
    }

    [Fact]
    public async Task a_head_is_answered_with_no_body_byte()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        var chunked = Json("ignored");
        chunked.Content.Headers.ContentLength = null;
        chunked.Headers.TransferEncodingChunked = true;
        _upstream.Answer(chunked);

        var answer = await ExchangeAsync(connection, $"HEAD /user HTTP/1.1\r\nHost: {ApiHost}\r\n\r\n");

        answer.ShouldBe("HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=us-ascii\r\nConnection: close\r\n\r\n");
    }

    [Theory]
    [InlineData(true, "https://uploads.broker.test/x")]
    [InlineData(false, "http://uploads.broker.test:443/x")]
    public async Task a_location_of_a_signed_host_comes_back_in_the_form_the_request_came_in(bool originForm, string location)
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        var created = Json("{}", HttpStatusCode.Created);
        created.Headers.Location = new Uri($"https://{UploadsHost}/x");
        _upstream.Answer(created);

        var answer = await ExchangeAsync(connection, originForm
            ? $"POST /x HTTP/1.1\r\nHost: {ApiHost}\r\nContent-Length: 0\r\n\r\n"
            : $"POST http://{ApiHost}:443/x HTTP/1.1\r\nHost: {ApiHost}\r\nContent-Length: 0\r\n\r\n");

        answer.ShouldContain($"\r\nLocation: {location}\r\n");
    }

    [Fact]
    public async Task an_expectation_gets_one_local_interim()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        _upstream.Answer(async (request, ct) =>
        {
            await request.Content!.ReadAsStringAsync(ct);
            return Json("{}");
        });

        var answer = await ExchangeAsync(connection, $"POST /x HTTP/1.1\r\nHost: {ApiHost}\r\nExpect: 100-continue\r\nContent-Length: 2\r\n\r\n{{}}");

        answer.ShouldStartWith("HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\n");
        _upstream.Requests.ShouldHaveSingleItem().Headers.ShouldNotContain(h => h.StartsWith("Expect", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- Refused

    [Theory]
    [InlineData("another host in Host", "GET /user HTTP/1.1\r\nHost: evil.example.com\r\n\r\n")]
    [InlineData("the provider's Git host in Host", "GET /user HTTP/1.1\r\nHost: git.broker.test\r\n\r\n")]
    [InlineData("another API host in the target", "GET http://uploads.broker.test:443/user HTTP/1.1\r\nHost: api.broker.test\r\n\r\n")]
    [InlineData("a dot segment", "GET /a/../b HTTP/1.1\r\nHost: api.broker.test\r\n\r\n")]
    [InlineData("a cookie", "GET /user HTTP/1.1\r\nHost: api.broker.test\r\nCookie: a=b\r\n\r\n")]
    [InlineData("a Git request", "GET http://git.broker.test:443/o/r/info/refs?service=git-upload-pack HTTP/1.1\r\nHost: git.broker.test\r\n\r\n")]
    [InlineData("two requests in one write", "GET /user HTTP/1.1\r\nHost: api.broker.test\r\n\r\nGET /second HTTP/1.1\r\nHost: api.broker.test\r\n\r\n")]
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
    public async Task an_unreadable_head_is_a_fixed_400_recorded_as_api_refused()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);

        var answer = await ExchangeAsync(connection, "GET /user\r\n\r\n");

        answer.ShouldBe(ExpectedRefusal("400 Bad Request", "the proxy request couldn't be read"));
        _upstream.Requests.ShouldBeEmpty();
        window.Record.Rows.ShouldHaveSingleItem().Verdict.ShouldBe(EgressAnswer.No(EgressRefusal.ApiRefused));
    }

    [Fact]
    public async Task a_path_to_the_git_host_is_refused_by_gits_own_rules_and_never_signed()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate, GitHost);

        var answer = await ExchangeAsync(connection, $"GET /octocat/private HTTP/1.1\r\nHost: {GitHost}\r\n\r\n");

        answer.ShouldBe(ExpectedRefusal("403 Forbidden", GitSmartRequest.NotAllowlisted));
        _upstream.Requests.ShouldBeEmpty();
        window.Record.Rows.ShouldHaveSingleItem().Verdict.ShouldBe(EgressAnswer.No(EgressRefusal.GitRefused));
    }

    [Fact]
    public async Task an_api_request_to_the_git_host_is_refused_by_gits_own_rules()
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate, GitHost);

        var answer = await ExchangeAsync(connection, $"GET http://{GitHost}:443/user HTTP/1.1\r\nHost: {GitHost}\r\n\r\n");

        answer.ShouldBe(ExpectedRefusal("403 Forbidden", GitSmartRequest.NotAllowlisted));
        _upstream.Requests.ShouldBeEmpty();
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

    [Theory]
    [InlineData("GET", "/repos/Octo/Hello/pulls", "octo/hello", GitOperation.ApiRead)]
    [InlineData("HEAD", "/user", "", GitOperation.ApiRead)]
    [InlineData("DELETE", "/repos/Octo/Hello", "octo/hello", GitOperation.ApiWrite)]
    [InlineData("GET", "/graphql", "", GitOperation.GraphQl)]
    public async Task a_signed_request_is_counted_once_by_its_operation_and_nothing_else_of_it_is_kept(string method, string path, string repository,
        GitOperation operation)
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        _upstream.Answer(Json("{}"));

        await ExchangeAsync(connection, $"{method} {path}?q=marker-query HTTP/1.1\r\nHost: {ApiHost}\r\nX-Marker: marker-header\r\n\r\n");

        window.Record.GitUses.ShouldBe([new GitUse(Kind.Id, _id, Account, repository, operation, 1)]);
        var kept = JsonSerializer.Serialize(window.Record) + window.Record;
        kept.ShouldNotContain("marker");
        kept.ShouldNotContain("pulls");
    }

    // ---------------------------------------------------------------- Cut

    [Theory]
    [InlineData("the connection removed")]
    [InlineData("the command ended")]
    [InlineData("the switch off")]
    public async Task a_cut_mid_stream_ends_the_exchange_incomplete(string cut)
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

        switch (cut)
        {
            case "the connection removed": gate.CutConnection(_id); break;
            case "the command ended": window.Dispose(); break;
            default: gate.CutOrg(Egress.EgressHarness.Org); break;
        }

        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        (await ReadToEndAsync(pair.Peer)).ShouldBe("");
        window.Dispose();
    }

    [Theory]
    [InlineData("the connection removed", "git credentials are unavailable; reconnect in Settings > Connections")]
    [InlineData("the switch off", "git credentials are unavailable; reconnect in Settings > Connections")]
    public async Task a_cut_between_opening_and_signing_sends_nothing(string cut, string sentence)
    {
        var gate = Gate();
        using var window = await WindowAsync(gate);
        using var connection = Admit(gate);
        _upstream.Created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _upstream.HoldCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = new GitHttpBroker(_upstream, TimeProvider.System).ServeAsync(pair.Served, connection, TimeSpan.FromMinutes(1), CancellationToken.None);
        await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes(Get("/user")));
        await _upstream.Created.Task.WaitAsync(TimeSpan.FromSeconds(10)); // parked between opening and signing

        if (cut == "the connection removed") gate.CutConnection(_id);
        else gate.CutOrg(Egress.EgressHarness.Org);
        _upstream.HoldCreate.SetResult();
        pair.PeerDone();
        var answer = await ReadToEndAsync(pair.Peer);
        await serving.WaitAsync(TimeSpan.FromSeconds(10));

        answer.ShouldBe(ExpectedRefusal("502 Bad Gateway", sentence));
        _upstream.Requests.ShouldBeEmpty();
        window.Record.GitUses.ShouldBeEmpty();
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
