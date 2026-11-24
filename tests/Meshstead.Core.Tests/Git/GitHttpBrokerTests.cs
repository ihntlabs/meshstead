using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The streaming Git broker (credential-brokered Git, Task 7): one admitted workspace connection carries exactly one checked,
/// signed smart-HTTP request. The transport-level <c>OK</c> already answered by the gate means admitted, not validated or signed:
/// a malformed or disallowed head is answered with the fixed 400/403 afterwards and reaches no upstream, and an upstream failure
/// is a fixed 502, never a false wire refusal. The credential is attached by <see cref="EgressConnection.Sign"/> - one atomic
/// step under the window gate - immediately before the single send, so a cut at the pre-sign seam signs nothing and a window that
/// closes while another stays open cannot break the signature. Bodies stream both ways with gates, truncation never gets complete
/// framing, every final response says <c>Connection: close</c>, and a pipelined second request is never signed. No token, no
/// <c>login:token</c> and no derived Basic value appears in the workspace bytes, the records or the logs.
/// </summary>
public sealed class GitHttpBrokerTests
{
    private const string Host = "git.broker.test";
    private const string Account = "octocat";
    private const string Secret = "broker-secret-0123456789abcd";
    private static readonly GitKind Kind = new();

    private static string Basic(string secret) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Account}:{secret}"));

    private static EgressWindows Gate(TimeProvider? time = null) =>
        new(new Egress.Policies { Policy = new(OrgOn: true) }, null, null, time, new GitProviderCatalog([Kind]));

    private static Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> ResolvedGit(Guid id, string secret) =>
        _ => Task.FromResult<IReadOnlyList<GitTransportOption>>(
            [new(new(Kind.Id, Host), Kind, id, new GitConnectionLease(Kind, id, Account, secret))]);

    private static async Task<(EgressWindow Window, EgressConnection Connection)> AdmitAsync(EgressWindows gate, Guid id,
        string secret, string? key = null)
    {
        var window = await gate.OpenAsync(key ?? Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, secret), CancellationToken.None);
        var connection = gate.Register(key ?? Egress.EgressHarness.Person);
        connection.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        return (window, connection);
    }

    private static GitHttpBroker Broker(Egress.StubGitUpstream upstream, TimeProvider? time = null) =>
        new(upstream, time ?? TimeProvider.System);

    private static Task ServeAsync(GitHttpBroker broker, EgressConnection connection, Stream workspace,
        TimeSpan? idle = null, CancellationToken stopping = default) =>
        broker.ServeAsync(workspace, connection, idle ?? TimeSpan.FromMinutes(1), stopping);

    // ---------------------------------------------------------------- Requests

    private static byte[] DiscoveryHead(string target = "/Octo/Repo.git/info/refs?service=git-upload-pack") =>
        Encoding.ASCII.GetBytes(
            $"GET http://{Host}:443{target} HTTP/1.1\r\n" +
            $"Host: {Host}\r\n" +
            "User-Agent: git/2.43.0\r\n" +
            "Accept: */*\r\n" +
            "Accept-Encoding: deflate, gzip\r\n" +
            "Git-Protocol: version=2\r\n" +
            "\r\n");

    private static byte[] UploadPackHead(long length, bool gzip = false, string? expect = null) =>
        Encoding.ASCII.GetBytes(
            $"POST http://{Host}:443/Octo/Repo.git/git-upload-pack HTTP/1.1\r\n" +
            $"Host: {Host}\r\n" +
            "User-Agent: git/2.43.0\r\n" +
            "Accept: */*\r\n" +
            "Content-Type: application/x-git-upload-pack-request\r\n" +
            (gzip ? "Content-Encoding: gzip\r\n" : "") +
            (expect is null ? "" : $"Expect: {expect}\r\n") +
            $"Content-Length: {length}\r\n" +
            "\r\n");

    private static byte[] ChunkedUploadPackHead(bool gzip = false) =>
        Encoding.ASCII.GetBytes(
            $"POST http://{Host}:443/Octo/Repo.git/git-upload-pack HTTP/1.1\r\n" +
            $"Host: {Host}\r\n" +
            "User-Agent: git/2.43.0\r\n" +
            "Accept: */*\r\n" +
            "Content-Type: application/x-git-upload-pack-request\r\n" +
            (gzip ? "Content-Encoding: gzip\r\n" : "") +
            "Transfer-Encoding: chunked\r\n" +
            "\r\n");

    private static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    private static byte[] Chunked(byte[] body) => [.. Encoding.ASCII.GetBytes($"{body.Length:x}\r\n"), .. body, .. "\r\n0\r\n\r\n"u8.ToArray()];

    private static byte[] ReceivePackHead(long length) =>
        Encoding.ASCII.GetBytes(
            $"POST http://{Host}:443/Octo/Repo.git/git-receive-pack HTTP/1.1\r\n" +
            $"Host: {Host}\r\n" +
            "Content-Type: application/x-git-receive-pack-request\r\n" +
            $"Content-Length: {length}\r\n" +
            "\r\n");

    // ---------------------------------------------------------------- Answers

    private static HttpResponseMessage TextResponse(string body, HttpStatusCode status = HttpStatusCode.OK,
        Action<HttpResponseMessage>? adjust = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.ASCII) };
        adjust?.Invoke(response);
        return response;
    }

    private static string ExpectedRefusal(string status, string sentence) =>
        $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n" +
        $"Content-Length: {Encoding.ASCII.GetByteCount(sentence + "\n")}\r\nConnection: close\r\n\r\n{sentence}\n";

    // ---------------------------------------------------------------- Reading the workspace side

    private static async Task<byte[]> ReadToEndAsync(System.Net.Sockets.NetworkStream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // hang guard: the row's own gates decide
        var into = new MemoryStream();
        try
        {
            await stream.CopyToAsync(into, timeout.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
            // A cut exchange closes how it closes; the bytes before the close are the evidence.
        }
        return into.ToArray();
    }

    private static async Task<string> ReadLineToAsync(System.Net.Sockets.NetworkStream stream, string end)
    {
        var bytes = await ReadToEndAsync(stream);
        var text = Encoding.ASCII.GetString(bytes);
        var at = text.IndexOf(end, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0);
        return text[..(at + end.Length)];
    }

    /// <summary>Reads to the stream's end; an IOException (a reset) propagates: an orderly close is what the row asserts.</summary>
    private static async Task<byte[]> ReadToEndStrictAsync(System.Net.Sockets.NetworkStream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // hang guard: the row's own gates decide
        var into = new MemoryStream();
        await stream.CopyToAsync(into, timeout.Token);
        return into.ToArray();
    }

    private static int Occurrences(string text, string of) => text.Split(of, StringSplitOptions.None).Length - 1;

    private static void NothingOfTheCredential(params string[] surfaces)
    {
        foreach (var surface in surfaces)
        {
            surface.ShouldNotContain(Secret);
            surface.ShouldNotContain($"{Account}:{Secret}");
            surface.ShouldNotContain(Basic(Secret));
        }
    }

    // ---------------------------------------------------------------- Rows

    [Fact]
    public async Task a_fetch_discovery_is_signed_with_exactly_basic_and_answered_with_connection_close()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer(TextResponse("001e# service=git-upload-pack\n"));
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            var text = Encoding.ASCII.GetString(bytes);
            text.ShouldBe(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/plain; charset=us-ascii\r\n" +
                "Content-Length: 30\r\n" +
                "Connection: close\r\n" +
                "\r\n" +
                "001e# service=git-upload-pack\n");
            var seen = upstream.Requests.ShouldHaveSingleItem();
            seen.Method.ShouldBe("GET");
            seen.Uri.ShouldBe($"https://{Host}/Octo/Repo.git/info/refs?service=git-upload-pack");
            seen.Version.ShouldBe(HttpVersion.Version11);
            seen.VersionPolicy.ShouldBe(HttpVersionPolicy.RequestVersionExact);
            seen.Authorization.ShouldBe($"Basic {Basic(Secret)}");
            seen.Headers.ShouldContain("git-protocol: version=2"); // the allowlist forwards the name lowercased
            seen.Headers.ShouldAllBe(h => !h.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase));
            seen.Headers.ShouldAllBe(h => !h.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase));
            // The workspace's Host and any workspace steering header never travel: the URI and the allowlist decide.
            seen.Headers.ShouldAllBe(h => !h.StartsWith("Host:", StringComparison.OrdinalIgnoreCase));

            var record = window.Record;
            record.Allowed.ShouldBe(1);
            record.Up.ShouldBe(DiscoveryHead().Length);
            record.Down.ShouldBe(bytes.Length);
            NothingOfTheCredential(text, record.ToString()!);
        }
    }

    [Fact]
    public async Task a_push_post_streams_its_length_body_and_keeps_gzip_content_encoding()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var body = Encoding.ASCII.GetBytes("gzip-pack-bytes");
            var upstream = new Egress.StubGitUpstream();
            byte[]? received = null;
            upstream.Answer(async (request, ct) =>
            {
                var into = new MemoryStream();
                await (await request.Content!.ReadAsStreamAsync()).CopyToAsync(into);
                received = into.ToArray();
                return TextResponse("ok");
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(Join(UploadPackHead(body.Length, gzip: true), body));
            pair.PeerDone();
            await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            var seen = upstream.Requests.ShouldHaveSingleItem();
            seen.Headers.ShouldContain("Content-Encoding: gzip");
            seen.ContentEncoding.ShouldBe("gzip");
            seen.ContentLength.ShouldBe(body.Length);
            received.ShouldBe(body);
        }
    }

    [Fact]
    public async Task a_chunked_push_body_is_decoded_for_the_upstream_and_rechunking_is_the_transports_choice()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var body = Encoding.ASCII.GetBytes("chunked-pack-payload");
            var upstream = new Egress.StubGitUpstream();
            byte[]? received = null;
            long? lengthSeen = null;
            upstream.Answer(async (request, ct) =>
            {
                lengthSeen = request.Content!.Headers.ContentLength;
                var into = new MemoryStream();
                await request.Content.CopyToAsync(into); // streamed, as the transport would over a connection
                received = into.ToArray();
                return TextResponse("ok");
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(Join(ChunkedUploadPackHead(), Chunked(body)));
            pair.PeerDone();
            await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            lengthSeen.ShouldBeNull(); // unknown length: the handler must re-chunk, never close-delimit
            received.ShouldBe(body);
        }
    }

    [Fact]
    public async Task request_bytes_reach_the_upstream_before_the_workspace_finished_sending()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var first = Encoding.ASCII.GetBytes("first-part-of-the-pack");
            var second = Encoding.ASCII.GetBytes("-second-part-of-the-pack");
            var body = first.Concat(second).ToArray();
            var upstream = new Egress.StubGitUpstream();
            var gotFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[]? received = null;
            upstream.Answer(async (request, ct) =>
            {
                var probe = new GatedProbe(gotFirst, release);
                await request.Content!.CopyToAsync(probe); // the transport streams the body as it arrives
                received = probe.Taken;
                return TextResponse("ok");
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(UploadPackHead(body.Length));
            await pair.Peer.WriteAsync(first);
            await gotFirst.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await pair.Peer.WriteAsync(second); // only now does the workspace's body complete
            pair.PeerDone();
            var releaseReading = release;
            releaseReading.TrySetResult();
            await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            received.ShouldBe(body);
        }
    }

    [Fact]
    public async Task response_bytes_start_before_the_upstream_body_ended()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            upstream.Answer((_, _) =>
            {
                var content = new StreamContent(new GatedBodyStream(Encoding.ASCII.GetBytes("pack-block"), entered, release));
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/x-git-upload-pack-result");
                response.Headers.TransferEncodingChunked = true;
                return Task.FromResult(response);
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            var expectedHead = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/x-git-upload-pack-result\r\n" +
                "Transfer-Encoding: chunked\r\n" +
                "Connection: close\r\n" +
                "\r\n");
            var head = new byte[expectedHead.Length];
            await ReadExactAsync(pair.Peer, head); // the response head arrives while the body is still held
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            release.TrySetResult();
            var rest = await ReadToEndStrictAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            head.ShouldBe(expectedHead);
            Encoding.ASCII.GetString(rest).ShouldBe("a\r\npack-block\r\n0\r\n\r\n");
        }
    }

    [Fact]
    public async Task multi_megabyte_bodies_cross_whole_in_both_directions()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var body = new byte[4 * 1024 * 1024];
            Random.Shared.NextBytes(body);
            var upstream = new Egress.StubGitUpstream();
            byte[]? received = null;
            upstream.Answer(async (request, ct) =>
            {
                var into = new MemoryStream();
                await request.Content!.CopyToAsync(into);
                received = into.ToArray();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(body)) };
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(Join(UploadPackHead(body.Length), body));
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            received.ShouldBe(body);
            var split = Encoding.ASCII.GetString(bytes).IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
            bytes.AsSpan(split).ToArray().ShouldBe(body);
        }
    }

    [Fact]
    public async Task a_wrong_path_head_is_a_fixed_403_and_nothing_reaches_the_upstream()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead("/not/a/repository/info/refs?service=git-upload-pack"));
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldBe(ExpectedRefusal("403 Forbidden", GitSmartRequest.NotAllowlisted));
            upstream.Sends.ShouldBe(0);
            window.Record.Rows.ShouldHaveSingleItem().Verdict.Refused.ShouldBe(EgressRefusal.GitRefused);
            NothingOfTheCredential(Encoding.ASCII.GetString(bytes));
        }
    }

    [Fact]
    public async Task a_head_naming_another_host_is_refused_and_unsigned()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes(
                "GET http://elsewhere.test:443/Octo/Repo.git/info/refs?service=git-upload-pack HTTP/1.1\r\n" +
                "Host: elsewhere.test\r\n\r\n"));
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldBe(ExpectedRefusal("403 Forbidden", GitSmartRequest.NotAllowlisted));
            upstream.Sends.ShouldBe(0);
        }
    }

    [Fact]
    public async Task a_head_carrying_its_own_authorization_is_refused_and_that_value_never_reaches_upstream()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            const string workspaceAuth = "Basic " + "d29ya3NwYWNlOnRva2Vu";
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer(TextResponse("should-never-serve")); // a defect that admits the head fails on the count, not here
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET http://{Host}:443/Octo/Repo.git/info/refs?service=git-upload-pack HTTP/1.1\r\n" +
                $"Host: {Host}\r\n" +
                $"Authorization: {workspaceAuth}\r\n\r\n"));
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldBe(ExpectedRefusal("403 Forbidden", GitSmartRequest.NotAllowlisted));
            upstream.Sends.ShouldBe(0);
            Encoding.ASCII.GetString(bytes).ShouldNotContain(workspaceAuth);
        }
    }

    [Fact]
    public async Task an_expect_100_continue_gets_one_local_interim_and_no_upstream_expect()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var body = Encoding.ASCII.GetBytes("pack-after-continue");
            var upstream = new Egress.StubGitUpstream();
            var seenBody = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            upstream.Answer(async (request, ct) =>
            {
                var into = new MemoryStream();
                await request.Content!.CopyToAsync(into);
                seenBody.TrySetResult(into.ToArray());
                return TextResponse("ok");
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(UploadPackHead(body.Length, expect: "100-continue"));
            // The local interim releases the body the workspace is holding; the upstream request carries no Expect.
            var interim = new byte["HTTP/1.1 100 Continue\r\n\r\n".Length];
            await ReadExactAsync(pair.Peer, interim);
            Encoding.ASCII.GetString(interim).ShouldBe("HTTP/1.1 100 Continue\r\n\r\n");

            await pair.Peer.WriteAsync(body);
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldContain("HTTP/1.1 200 OK\r\n");
            Occurrences(Encoding.ASCII.GetString(bytes), "100 Continue").ShouldBe(0);
            var seen = upstream.Requests.ShouldHaveSingleItem();
            seen.Headers.ShouldAllBe(h => !h.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase));
            (await seenBody.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(body);
        }
    }

    [Fact]
    public async Task an_upstream_redirect_is_returned_not_followed_and_a_same_provider_location_is_rewritten()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer(TextResponse("", HttpStatusCode.MovedPermanently,
                r => r.Headers.Location = new Uri("/Octo/Moved.git/info/refs?service=git-upload-pack", UriKind.Relative)));
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            var text = Encoding.ASCII.GetString(bytes);
            text.ShouldStartWith("HTTP/1.1 301");
            text.ShouldContain($"Location: http://{Host}:443/Octo/Moved.git/info/refs?service=git-upload-pack\r\n");
            upstream.Sends.ShouldBe(1); // the broker never follows it upstream
        }
    }

    [Fact]
    public async Task a_follow_up_to_a_rewritten_location_is_a_fresh_checked_and_signed_request()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var upstream = new Egress.StubGitUpstream();
        upstream.Answer(TextResponse("", HttpStatusCode.MovedPermanently,
            r => r.Headers.Location = new Uri("/Octo/Moved.git/info/refs?service=git-upload-pack", UriKind.Relative)));
        upstream.Answer(TextResponse("refs-ok"));

        var (firstWindow, firstConnection) = await AdmitAsync(gate, id, Secret);
        using (firstWindow)
        using (firstConnection)
        {
            using var first = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), firstConnection, first.Served);
            await first.Peer.WriteAsync(DiscoveryHead());
            first.PeerDone();
            await ReadToEndAsync(first.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // The rewritten Location turns Git's follow-up into a fresh workspace request: admitted, checked, signed anew.
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            using var second = await Egress.LoopbackPair.StartAsync();
            var servingAgain = ServeAsync(Broker(upstream), connection, second.Served);
            await second.Peer.WriteAsync(DiscoveryHead("/Octo/Moved.git/info/refs?service=git-upload-pack"));
            second.PeerDone();
            var bytes = await ReadToEndAsync(second.Peer);
            await servingAgain.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldContain("HTTP/1.1 200 OK\r\n");
            upstream.Requests.Count.ShouldBe(2);
            upstream.Requests.ShouldAllBe(r => r.Authorization == $"Basic {Basic(Secret)}");
        }
    }

    [Fact]
    public async Task an_off_provider_redirect_is_returned_unchanged_and_not_followed()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer(TextResponse("", HttpStatusCode.Found,
                r => r.Headers.Location = new Uri("https://accounts.example.test/login")));
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            var text = Encoding.ASCII.GetString(bytes);
            text.ShouldContain("Location: https://accounts.example.test/login\r\n");
            upstream.Requests.ShouldHaveSingleItem().Uri.ShouldStartWith($"https://{Host}/");
        }
    }

    [Fact]
    public async Task an_upstream_failure_is_a_fixed_502_and_the_row_still_says_admitted_and_signed()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer((_, _) => throw new HttpRequestException("the dial failed"));
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldBe(ExpectedRefusal("502 Bad Gateway", "the git provider could not be reached"));
            // The OK row means admitted and signed, not reached: the 502 stands beside it, exactly as the design says.
            var row = window.Record.Rows.ShouldHaveSingleItem();
            row.Verdict.ShouldBe(EgressAnswer.Ok);
            window.Record.Allowed.ShouldBe(1);
        }
    }

    [Fact]
    public async Task an_unframed_upstream_body_is_a_fixed_502()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NonSeekStream(Encoding.ASCII.GetBytes("data"))) }));
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldBe(ExpectedRefusal("502 Bad Gateway", "the git provider could not be reached"));
        }
    }

    [Fact]
    public async Task one_request_per_connection_a_pipelined_second_is_never_signed()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer(TextResponse("refs-ok"));
            upstream.Answer(TextResponse("refs-ok-again")); // a mutant answering a second request fails on the count, not here
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            // The one response, read by its exact framing: no waiting for the close, so a defect
            // that keeps the connection open cannot hide behind this read.
            var expected = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/plain; charset=us-ascii\r\n" +
                "Content-Length: 7\r\n" +
                "Connection: close\r\n" +
                "\r\n" +
                "refs-ok");
            var first = new byte[expected.Length];
            await ReadExactAsync(pair.Peer, first);
            first.ShouldBe(expected);

            // The exchange is answered; the connection is still draining. A second request written
            // now is consumed by the drain - or, under a defect, signed and answered - but it never
            // becomes an upstream request, and no second response is written.
            await pair.Peer.WriteAsync(DiscoveryHead("/Octo/Other.git/info/refs?service=git-upload-pack"));
            var drained = ReadToEndStrictAsync(pair.Peer); // completes only when the broker's close arrives
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
            (await drained).ShouldBeEmpty();

            upstream.Sends.ShouldBe(1);
            var seen = upstream.Requests.ShouldHaveSingleItem();
            seen.Uri.ShouldBe($"https://{Host}/Octo/Repo.git/info/refs?service=git-upload-pack");
        }
    }

    [Fact]
    public async Task an_upstream_declared_length_that_ends_early_aborts_before_completing()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer((_, _) =>
            {
                var content = new StreamContent(new MemoryStream(Encoding.ASCII.GetBytes("ab")));
                content.Headers.TryAddWithoutValidation("Content-Length", "16");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            // Two bytes of a declared sixteen crossed; the close is not a completion.
            Encoding.ASCII.GetString(bytes).ShouldBe(
                "HTTP/1.1 200 OK\r\nContent-Length: 16\r\nConnection: close\r\n\r\nab");
        }
    }

    [Fact]
    public async Task an_upstream_chunked_body_that_ends_early_never_gets_its_zero_chunk()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            upstream.Answer((_, _) =>
            {
                var content = new StreamContent(new BrokenBodyStream(Encoding.ASCII.GetBytes("partial")));
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                response.Headers.TransferEncodingChunked = true;
                return Task.FromResult(response);
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            var text = Encoding.ASCII.GetString(bytes);
            text.ShouldContain("\r\n7\r\npartial\r\n");
            text.ShouldNotContain("0\r\n\r\n");
        }
    }

    [Fact]
    public async Task an_idle_exchange_is_cut_after_the_idle_limit()
    {
        var time = new ManualTime();
        var gate = Gate(time);
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            upstream.Answer((_, _) =>
            {
                var content = new StreamContent(new GatedBodyStream(Encoding.ASCII.GetBytes("x"), entered, new()));
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                content.Headers.TryAddWithoutValidation("Content-Length", "10");
                return Task.FromResult(response);
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream, time), connection, pair.Served, TimeSpan.FromSeconds(30));

            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(31)); // the idle deadline, on the manual clock

            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            // The head and the one body byte that crossed; the stalled rest contributed nothing and the close is not a completion.
            Encoding.ASCII.GetString(bytes).ShouldBe(
                "HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\nx");
        }
    }

    [Fact]
    public async Task an_upstream_that_never_answers_is_cut_after_the_idle_limit()
    {
        var time = new ManualTime();
        var gate = Gate(time);
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            upstream.Answer(async (request, ct) =>
            {
                received.TrySetResult(); // the request arrived whole; the upstream then stays silent
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException();
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream, time), connection, pair.Served, TimeSpan.FromSeconds(30));

            await pair.Peer.WriteAsync(DiscoveryHead());
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(31)); // the header wait is idle-bounded like every other step
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            bytes.ShouldBeEmpty(); // ended on the idle limit, not answered, not a false completion
            var row = window.Record.Rows.ShouldHaveSingleItem();
            row.Verdict.ShouldBe(EgressAnswer.Ok);
            row.Cut.ShouldBeNull();
        }
    }

    [Fact]
    public async Task a_window_close_mid_response_cuts_the_exchange()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            upstream.Answer((_, _) =>
            {
                var content = new StreamContent(new SplitGatedStream(
                    Encoding.ASCII.GetBytes("xyz"), Encoding.ASCII.GetBytes("0123456"), entered, release));
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                content.Headers.TryAddWithoutValidation("Content-Length", "10");
                return Task.FromResult(response);
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            window.Dispose(); // the command ends: the exchange is cut, not completed
            release.TrySetResult(); // freed at once, so a defect that ignores the cut completes the body and is seen

            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldBe(
                "HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\nxyz");
            var row = window.Record.Rows.ShouldHaveSingleItem();
            row.Verdict.ShouldBe(EgressAnswer.Ok);
            row.Cut.ShouldBe(EgressEnd.CommandEnded);
        }
    }

    [Fact]
    public async Task a_revocation_mid_response_cuts_the_exchange_and_marks_the_row()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            upstream.Answer((_, _) =>
            {
                var content = new StreamContent(new SplitGatedStream(
                    Encoding.ASCII.GetBytes("xyz"), Encoding.ASCII.GetBytes("0123456"), entered, release));
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                content.Headers.TryAddWithoutValidation("Content-Length", "10");
                return Task.FromResult(response);
            });
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            gate.CutConnection(id); // the credential is gone mid-exchange
            release.TrySetResult(); // freed at once, so a defect that ignores the cut completes the body and is seen

            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldBe(
                "HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\nxyz");
            var row = window.Record.Rows.ShouldHaveSingleItem();
            row.Verdict.ShouldBe(EgressAnswer.Ok);
            row.Cut.ShouldBe(EgressEnd.ConnectionRevoked);
            NothingOfTheCredential(window.Record.ToString()!);
        }
    }

    [Fact]
    public async Task a_connection_idle_before_its_head_is_a_fixed_400_with_the_git_refused_row()
    {
        var time = new ManualTime();
        var gate = Gate(time);
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream, time), connection, pair.Served, TimeSpan.FromSeconds(30));

            time.Advance(TimeSpan.FromSeconds(31)); // no head byte ever arrived: the reader's own limit answers it
            var bytes = await ReadToEndAsync(pair.Peer);
            pair.PeerDone();
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            Encoding.ASCII.GetString(bytes).ShouldBe(ExpectedRefusal("400 Bad Request", EgressWire.Says(EgressRefusal.BadRequest)));
            upstream.Sends.ShouldBe(0);
            window.Record.Rows.ShouldHaveSingleItem().Verdict.Refused.ShouldBe(EgressRefusal.GitRefused);
        }
    }

    [Fact]
    public async Task a_connection_revoked_before_its_head_is_read_records_the_cut_and_sends_nothing()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            gate.CutConnection(id); // strictly before the head exists: the read is cancelled, not answered
            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            bytes.ShouldBeEmpty(); // no HTTP answer on a cut connection; the cut's row is the record
            upstream.Sends.ShouldBe(0);
            var row = window.Record.Rows.ShouldHaveSingleItem();
            row.Verdict.Refused.ShouldBe(EgressRefusal.GitUnavailable);
        }
    }

    [Fact]
    public async Task a_connection_whose_window_closes_before_its_head_is_read_records_no_command()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            window.Dispose();
            await pair.Peer.WriteAsync(DiscoveryHead());
            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            bytes.ShouldBeEmpty();
            upstream.Sends.ShouldBe(0);
            // Every window closed before the refusal: the gate counts it unwindowed rather than on a closed window's
            // record, the same accounting the no-command refusal has always had.
            gate.UnloggedKeys.ShouldBe(1);
        }
    }

    [Fact]
    public async Task a_cut_at_the_pre_sign_seam_signs_nothing()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EgressWindow? window = null;
        EgressConnection? connection = null;
        try
        {
            (window, connection) = await AdmitAsync(gate, id, Secret);
            var upstream = new Egress.StubGitUpstream { HoldCreate = hold, Created = created };
            upstream.Answer(TextResponse("should-never-serve")); // a mutant that sends anyway fails on the count, not here
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            await created.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the broker is parked between Open and Sign
            gate.CutConnection(id);
            hold.TrySetResult();

            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            // Revoked at the seam: the atomic Sign refused, so nothing went upstream and the fixed 502 says why.
            upstream.Sends.ShouldBe(0); // named first: a defect that sends anyway fails here, on the count
            Encoding.ASCII.GetString(bytes).ShouldBe(
                ExpectedRefusal("502 Bad Gateway", EgressWire.Says(EgressRefusal.GitUnavailable)));
            NothingOfTheCredential(Encoding.ASCII.GetString(bytes));
        }
        finally
        {
            connection?.Dispose();
            window?.Dispose();
        }
    }

    [Fact]
    public async Task a_window_that_closes_at_the_pre_sign_seam_cannot_break_the_signature()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, "closing-secret"), CancellationToken.None);
        using var b = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, "staying-secret"), CancellationToken.None);
        EgressConnection? connection = null;
        try
        {
            var upstream = new Egress.StubGitUpstream { HoldCreate = hold, Created = created };
            upstream.Answer(TextResponse("refs-ok"));
            using var pair = await Egress.LoopbackPair.StartAsync();
            connection = gate.Register(Egress.EgressHarness.Person);
            connection.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
            var serving = ServeAsync(Broker(upstream), connection, pair.Served);

            await pair.Peer.WriteAsync(DiscoveryHead());
            await created.Task.WaitAsync(TimeSpan.FromSeconds(10));
            a.Dispose(); // one same-id window closes while the other stays open
            hold.TrySetResult();

            pair.PeerDone();
            var bytes = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            // The signature took the secret from the still-open window's live lease, not from the closed one's dead lease.
            var seen = upstream.Requests.ShouldHaveSingleItem();
            seen.Authorization.ShouldBe($"Basic {Basic("staying-secret")}");
            Encoding.ASCII.GetString(bytes).ShouldContain("HTTP/1.1 200 OK\r\n");
            NothingOfTheCredential(Encoding.ASCII.GetString(bytes));
        }
        finally
        {
            connection?.Dispose();
            a.Dispose();
        }
    }

    [Fact]
    public async Task a_queued_body_after_a_refusal_is_drained_within_the_bound()
    {
        var time = new ManualTime();
        var gate = Gate(time);
        var id = Guid.NewGuid();
        var (window, connection) = await AdmitAsync(gate, id, Secret);
        using (window)
        using (connection)
        {
            var upstream = new Egress.StubGitUpstream();
            var peer = new ScriptedPeer(); // every read and write is test-driven and observable
            var serving = ServeAsync(Broker(upstream, time), connection, peer, TimeSpan.FromSeconds(30));

            // A disallowed head, answered with the fixed 403; its body crosses afterwards, while the
            // broker's bounded drain is open. Under 16 KiB the drain takes the queued bytes before
            // the close (no claim is made past the bound; the drain is a best-effort guard). The
            // drain's read is observed directly: a defect that skips the drain never makes it.
            peer.Offer(DiscoveryHead("/not/a/repository"));
            await peer.WrittenCount(1);
            peer.Written.ShouldBe(Encoding.ASCII.GetBytes(
                ExpectedRefusal("403 Forbidden", GitSmartRequest.NotAllowlisted)));
            await peer.EnteredCount(2).WaitAsync(TimeSpan.FromSeconds(10)); // read 1 was the head; read 2 is the drain

            var body = new byte[8 * 1024];
            Random.Shared.NextBytes(body);
            peer.Offer(body);
            time.Advance(GitResponseWriter.DrainIdle); // the whole-drain deadline ends the drain mid-wait
            await serving.WaitAsync(TimeSpan.FromSeconds(10));

            upstream.Sends.ShouldBe(0);
        }
    }

    /// <summary>An in-memory workspace peer the test drives: reads complete only when bytes are offered (signalling every
    /// entered read), writes accumulate for the test to inspect.</summary>
    private sealed class ScriptedPeer : Stream
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource> _entered = [];
        private readonly List<TaskCompletionSource> _writtenCount = [];
        private readonly MemoryStream _written = new();
        private byte[]? _queued;
        private Memory<byte> _buffer;
        private TaskCompletionSource<int>? _pending;
        private int _reads;

        public Task EnteredCount(int n)
        {
            lock (_gate)
            {
                while (_entered.Count < n) _entered.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                return _entered[n - 1].Task;
            }
        }

        public Task WrittenCount(int n)
        {
            lock (_gate)
            {
                while (_writtenCount.Count < n) _writtenCount.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                return _writtenCount[n - 1].Task;
            }
        }

        public byte[] Written => _written.ToArray();

        public void Offer(byte[] bytes)
        {
            lock (_gate)
            {
                if (_pending is { } pending)
                {
                    var n = Math.Min(bytes.Length, _buffer.Length);
                    bytes.AsMemory(0, n).CopyTo(_buffer);
                    _pending = null;
                    pending.TrySetResult(n);
                }
                else
                {
                    _queued = bytes;
                }
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _reads++;
                while (_entered.Count < _reads) _entered.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                _entered[_reads - 1].TrySetResult();
                if (_queued is { } queued)
                {
                    _queued = null;
                    var n = Math.Min(queued.Length, buffer.Length);
                    queued.AsMemory(0, n).CopyTo(buffer);
                    return ValueTask.FromResult(n);
                }
                _buffer = buffer;
                var wait = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending = wait;
                if (cancellationToken.CanBeCanceled)
                    cancellationToken.Register(static (state, token) =>
                        ((TaskCompletionSource<int>)state!).TrySetCanceled(token), wait);
                return new ValueTask<int>(wait.Task);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _written.Write(buffer.Span);
                foreach (var signal in _writtenCount) signal.TrySetResult();
            }
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---------------------------------------------------------------- Streams and kinds

    private static async Task ReadExactAsync(System.Net.Sockets.NetworkStream stream, byte[] into)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // hang guard
        var at = 0;
        while (at < into.Length)
        {
            var n = await stream.ReadAsync(into.AsMemory(at), timeout.Token);
            n.ShouldBeGreaterThan(0);
            at += n;
        }
    }

    /// <summary>Yields its block once, then waits for the release: <see cref="Entered"/> fires when the read that stalls begins,
    /// so a test that awaits it knows the writer's idle timer for that read is already registered.</summary>
    private sealed class GatedBodyStream(byte[] block, TaskCompletionSource entered, TaskCompletionSource release) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at < block.Length)
            {
                var n = Math.Min(buffer.Length, block.Length - _at);
                block.AsMemory(_at, n).CopyTo(buffer);
                _at += n;
                return n;
            }
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Yields its first block, then - after the release - its last block: an exchange that would complete if
    /// nobody cut it, so a cut that never arrives shows as a completed body.</summary>
    private sealed class SplitGatedStream(byte[] first, byte[] last, TaskCompletionSource entered, TaskCompletionSource release) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at < first.Length)
            {
                var n = Math.Min(buffer.Length, first.Length - _at);
                first.AsMemory(_at, n).CopyTo(buffer);
                _at += n;
                return n;
            }
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            var rest = Math.Min(buffer.Length, last.Length);
            last.AsMemory(0, rest).CopyTo(buffer);
            return rest;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Yields its bytes, then fails: the chunked upstream ended early.</summary>
    private sealed class BrokenBodyStream(byte[] prefix) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at >= prefix.Length) throw new IOException("the upstream ended");
            var n = Math.Min(buffer.Length, prefix.Length - _at);
            prefix.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return ValueTask.FromResult(n);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The target of a streamed content copy: the first write signals, later writes wait for the test's release -
    /// the upstream sees the first bytes while the workspace has sent nothing more.</summary>
    private sealed class GatedProbe(TaskCompletionSource gotFirst, TaskCompletionSource release) : Stream
    {
        private readonly MemoryStream _taken = new();
        private bool _signalled;

        public byte[] Taken => _taken.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_signalled)
            {
                _signalled = true;
                gotFirst.TrySetResult();
            }
            else
            {
                await release.Task.WaitAsync(cancellationToken);
            }
            _taken.Write(buffer.Span);
        }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>A read-only stream that reports no length: what a response without Content-Length looks like.</summary>
    private sealed class NonSeekStream(byte[] bytes) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at >= bytes.Length) return ValueTask.FromResult(0);
            var n = Math.Min(buffer.Length, bytes.Length - _at);
            bytes.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A Git provider at the test host, as the catalog tests build one.</summary>
    private sealed class GitKind : IGitConnectionKind
    {
        public string Id => "git";
        public string DisplayName => "";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => [GitHttpBrokerTests.Host];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => GitHttpBrokerTests.Host;
        public string HttpsRemotePrefix => $"https://{GitHttpBrokerTests.Host}/";
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }
}
