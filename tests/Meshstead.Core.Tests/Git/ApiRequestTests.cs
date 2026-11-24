using System.Net;
using System.Text;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The API classifier (gh in the workspace, Task 4): whether one bounded workspace head is a request the broker signs for an admitted API
/// host, and the upstream request it becomes. There is no list of operations: what is checked is the form - the method, the version, the
/// target on the admitted host, the framing and the headers - so that what was checked is exactly what is sent. Nothing is read from the
/// body, and a refusal is one fixed sentence.
/// </summary>
public sealed class ApiRequestTests
{
    private const string Host = "api.example.com";

    private static GitRequestHead Head(string line, string[]? headers = null, string after = "")
    {
        var parts = line.Split(' ');
        return new GitRequestHead(parts[0], parts[1], parts[2],
            [.. (headers ?? []).Select(h => new KeyValuePair<string, string>(h[..h.IndexOf(':')], h[(h.IndexOf(':') + 1)..].TrimStart(' ')))],
            Encoding.ASCII.GetBytes(after));
    }

    private static (bool Accepted, ApiTarget? Target, HttpRequestMessage? Request) Try(GitRequestHead head, string body = "")
    {
        var accepted = ApiRequest.TryCreate(head, new MemoryStream(Encoding.ASCII.GetBytes(body)), Host, out var target, out var request);
        (target is not null).ShouldBe(accepted);
        (request is not null).ShouldBe(accepted);
        return (accepted, target, request);
    }

    /// <summary>The proxy's form, or the socket's with its one Host, of a request for <paramref name="path"/>.</summary>
    private static GitRequestHead Form(bool origin, string path, string method = "GET", string[]? headers = null, string after = "") => origin
        ? Head($"{method} {path} HTTP/1.1", [$"Host: {Host}", .. headers ?? []], after)
        : Head($"{method} http://{Host}:443{path} HTTP/1.1", [$"Host: {Host}:443", .. headers ?? []], after);

    /// <summary>The bytes a request's content sends, or null for none.</summary>
    private static async Task<string?> BodyAsync(HttpRequestMessage request) => request.Content is null ? null : await request.Content.ReadAsStringAsync();

    private static string[] Sent(HttpRequestMessage request) =>
        [.. request.Headers.NonValidated.SelectMany(h => h.Value.Select(v => $"{h.Key}: {v}"))
            .Concat(request.Content?.Headers.NonValidated.Where(h => h.Key != "Content-Length").SelectMany(h => h.Value.Select(v => $"{h.Key}: {v}")) ?? [])
            .Order(StringComparer.Ordinal)];

    // ---------------------------------------------------------------- The target

    [Theory]
    [InlineData("GET http://api.example.com:443/user?per_page=1 HTTP/1.1", null, false)]
    [InlineData("GET http://api.example.com:443/user?per_page=1 HTTP/1.1", "Host: api.example.com", false)]
    [InlineData("GET HTTP://api.example.com:443/user?per_page=1 HTTP/1.1", "Host: api.example.com:443", false)]
    [InlineData("GET /user?per_page=1 HTTP/1.1", "Host: api.example.com", true)]
    [InlineData("GET /user?per_page=1 HTTP/1.1", "Host: api.example.com:443", true)]
    public void both_forms_make_the_one_canonical_upstream_target(string line, string? host, bool originForm)
    {
        var (accepted, target, request) = Try(Head(line, host is null ? [] : [host]));

        accepted.ShouldBeTrue();
        request!.RequestUri!.OriginalString.ShouldBe("https://api.example.com/user?per_page=1");
        request.RequestUri.PathAndQuery.ShouldBe("/user?per_page=1");
        request.RequestUri.Port.ShouldBe(443);
        target!.UpstreamUri.ShouldBeSameAs(request.RequestUri);
        target.Host.ShouldBe(Host);
        target.OriginForm.ShouldBe(originForm);
        target.ExpectContinue.ShouldBeFalse();
        request.Method.ShouldBe(HttpMethod.Get);
        request.Version.ShouldBe(HttpVersion.Version11);
        request.VersionPolicy.ShouldBe(HttpVersionPolicy.RequestVersionExact);
        request.Content.ShouldBeNull();
        request.Headers.Host.ShouldBeNull();
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/repos/o/r/contents/a%20b")]
    [InlineData("/search/issues?q=repo%3Ao%2Fr+is%3Apr")]
    [InlineData("/repos/o/r/git/refs/heads%2Ffeature%2Fx")]
    [InlineData("/repos/o/r/contents/%41%62?ref=%7e")]
    [InlineData("/repos/o/r/contents/.github/a..b/...")]
    [InlineData("/x?y=../z/./w&q=%2e%2e")]
    [InlineData("/a//b")]
    [InlineData("/x?")]
    [InlineData("/x?a=b?c=d")]
    [InlineData("/%252e%252e/x")]
    [InlineData("/x|y{z}^`\"<>")]
    public void the_raw_path_and_query_reach_the_upstream_unchanged(string path)
    {
        foreach (var origin in new[] { false, true })
        {
            var (accepted, _, request) = Try(Form(origin, path));

            accepted.ShouldBeTrue(path);
            request!.RequestUri!.PathAndQuery.ShouldBe(path);
            request.RequestUri.Host.ShouldBe(Host);
        }
    }

    [Fact]
    public async Task what_goes_on_the_wire_is_the_raw_path_and_query()
    {
        // The stack itself, over a socket: the request line the upstream reads is the one that was checked.
        using var pair = await Egress.LoopbackPair.StartAsync();
        var (_, _, request) = Try(Form(true, "/repos/o/r/contents/a%20b%2Fc?ref=%7e&x=%41"));
        request!.RequestUri = new Uri("http" + request.RequestUri!.OriginalString["https".Length..], new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(pair.Served) });
        var sending = client.SendAsync(request);

        var buffer = new byte[4096];
        var read = await pair.Peer.ReadAsync(buffer);
        await pair.Peer.WriteAsync("HTTP/1.1 204 No Content\r\n\r\n"u8.ToArray());
        await sending;

        Encoding.ASCII.GetString(buffer, 0, read).ShouldStartWith("GET /repos/o/r/contents/a%20b%2Fc?ref=%7e&x=%41 HTTP/1.1\r\n");
    }

    public static readonly TheoryData<string, string, string[]> Refused = new()
    {
        { "HTTP/1.0", "GET http://api.example.com:443/user HTTP/1.0", [] },
        { "HTTP/2", "GET http://api.example.com:443/user HTTP/2", [] },
        { "OPTIONS", "OPTIONS http://api.example.com:443/user HTTP/1.1", [] },
        { "TRACE", "TRACE http://api.example.com:443/user HTTP/1.1", [] },
        { "CONNECT", "CONNECT api.example.com:443 HTTP/1.1", [] },
        { "a method in lower case", "get http://api.example.com:443/user HTTP/1.1", [] },
        { "a method of no kind", "PROPFIND http://api.example.com:443/user HTTP/1.1", [] },
        { "another host in the target", "GET http://evil.example.com:443/user HTTP/1.1", [] },
        { "another host in the target, the admitted one in Host", "GET http://evil.example.com:443/user HTTP/1.1", ["Host: api.example.com"] },
        { "another host in Host, absolute form", "GET http://api.example.com:443/user HTTP/1.1", ["Host: evil.example.com"] },
        { "another host in a second Host, absolute form", "GET http://api.example.com:443/user HTTP/1.1", ["Host: api.example.com", "Host: evil.example.com"] },
        { "another host in Host, origin form", "GET /user HTTP/1.1", ["Host: evil.example.com"] },
        { "another case of the host", "GET http://API.example.com:443/user HTTP/1.1", [] },
        { "a host that only starts the same", "GET http://api.example.com.evil.test:443/user HTTP/1.1", [] },
        { "no Host in origin form", "GET /user HTTP/1.1", [] },
        { "two Hosts in origin form", "GET /user HTTP/1.1", ["Host: api.example.com", "Host: api.example.com"] },
        { "two Hosts that differ in origin form", "GET /user HTTP/1.1", ["Host: api.example.com", "Host: evil.example.com"] },
        { "another port in Host", "GET /user HTTP/1.1", ["Host: api.example.com:80"] },
        { "a padded port in Host", "GET /user HTTP/1.1", ["Host: api.example.com:0443"] },
        { "userinfo in Host", "GET /user HTTP/1.1", ["Host: user@api.example.com"] },
        { "port 80", "GET http://api.example.com:80/user HTTP/1.1", [] },
        { "another port as long as 443", "GET http://api.example.com:444/user HTTP/1.1", [] },
        { "a longer host, as long as the port", "GET http://api.example.com.xyz/user HTTP/1.1", [] },
        { "no port", "GET http://api.example.com/user HTTP/1.1", [] },
        { "a padded port", "GET http://api.example.com:0443/user HTTP/1.1", [] },
        { "https in the target", "GET https://api.example.com:443/user HTTP/1.1", [] },
        { "userinfo", "GET http://user@api.example.com:443/user HTTP/1.1", [] },
        { "userinfo that reads as the host", "GET http://api.example.com:443@evil.test/user HTTP/1.1", [] },
        { "no path", "GET http://api.example.com:443 HTTP/1.1", [] },
        { "a query and no path", "GET http://api.example.com:443?x=1 HTTP/1.1", [] },
        { "an authority that ends at a backslash", "GET http://api.example.com:443\\@evil.test/ HTTP/1.1", [] },
        { "two slashes in origin form", "GET //evil.test/user HTTP/1.1", ["Host: api.example.com"] },
        { "an asterisk", "GET * HTTP/1.1", ["Host: api.example.com"] },
        { "a fragment", "GET http://api.example.com:443/user#x HTTP/1.1", [] },
        { "a fragment in origin form", "GET /user#x HTTP/1.1", ["Host: api.example.com"] },
        { "a backslash in the path", "GET http://api.example.com:443/a\\b HTTP/1.1", [] },
        { "a backslash in the query", "GET http://api.example.com:443/a?b=\\c HTTP/1.1", [] },
        { "a . segment", "GET http://api.example.com:443/a/./b HTTP/1.1", [] },
        { "a .. segment", "GET http://api.example.com:443/a/../b HTTP/1.1", [] },
        { "a last .. segment", "GET http://api.example.com:443/a/.. HTTP/1.1", [] },
        { "a .. segment in origin form", "GET /a/../b HTTP/1.1", ["Host: api.example.com"] },
        { "an encoded . segment", "GET http://api.example.com:443/a/%2e/b HTTP/1.1", [] },
        { "an encoded .. segment", "GET http://api.example.com:443/a/%2E%2e/b HTTP/1.1", [] },
        { "a half-encoded .. segment", "GET http://api.example.com:443/a/.%2e HTTP/1.1", [] },
        { "the other half encoded", "GET http://api.example.com:443/a/%2E./b HTTP/1.1", [] },
        { "a .. segment behind an encoded slash", "GET http://api.example.com:443/a%2f..%2Fb HTTP/1.1", [] },
        { "a .. segment behind an encoded backslash", "GET http://api.example.com:443/a%5c..%5Cb HTTP/1.1", [] },
        { "two lengths", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: 1", "Content-Length: 1"] },
        { "both framings", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: 1", "Transfer-Encoding: chunked"] },
        { "two codings", "POST http://api.example.com:443/x HTTP/1.1", ["Transfer-Encoding: chunked", "Transfer-Encoding: chunked"] },
        { "a coding before chunked", "POST http://api.example.com:443/x HTTP/1.1", ["Transfer-Encoding: gzip, chunked"] },
        { "another coding", "POST http://api.example.com:443/x HTTP/1.1", ["Transfer-Encoding: identity"] },
        { "a signed length", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: +1"] },
        { "a negative length", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: -1"] },
        { "a list of lengths", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: 1, 1"] },
        { "an empty length", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length:"] },
        { "a length over a long", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: 9223372036854775808"] },
        { "a bad length on a GET", "GET http://api.example.com:443/x HTTP/1.1", ["Content-Length: x"] },
        { "Content-Encoding: br", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: 1", "Content-Encoding: br"] },
        { "Content-Encoding: br with no body", "GET http://api.example.com:443/x HTTP/1.1", ["Content-Encoding: br"] },
        { "two content encodings", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: 1", "Content-Encoding: gzip", "Content-Encoding: gzip"] },
        { "a cookie", "GET http://api.example.com:443/x HTTP/1.1", ["Cookie: a=b"] },
        { "a cookie that Connection nominates", "GET http://api.example.com:443/x HTTP/1.1", ["Connection: cookie", "Cookie: a=b"] },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void anything_else_is_refused(string situation, string line, string[] headers)
    {
        Try(Head(line, headers)).Accepted.ShouldBeFalse(situation);
        ApiRequest.Refused.ShouldBe("the request is not one the signed route takes");
    }

    [Theory]
    [InlineData("GET", new string[0])]
    [InlineData("DELETE", new string[0])]
    [InlineData("POST", new[] { "Content-Length: 0" })]
    public void bytes_after_a_head_with_no_body_are_refused(string method, string[] framing) =>
        Try(Form(true, "/x", method, framing, after: "GET /second HTTP/1.1\r\nHost: api.example.com\r\n\r\n")).Accepted.ShouldBeFalse();

    // ---------------------------------------------------------------- Methods and bodies

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task each_method_may_have_no_body(string method)
    {
        var (accepted, _, request) = Try(Form(true, "/x", method), body: "never read");

        accepted.ShouldBeTrue();
        request!.Method.Method.ShouldBe(method);
        (await BodyAsync(request)).ShouldBeNull();
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task each_method_may_have_a_body_of_a_declared_length(string method)
    {
        var (accepted, _, request) = Try(Form(true, "/x", method, ["Content-Length: 8", "Content-Type: anything/at-all; x=y"], after: "{\"a\""), body: ":1}}the rest");

        accepted.ShouldBeTrue();
        request!.Content!.Headers.ContentLength.ShouldBe(8);
        (await BodyAsync(request)).ShouldBe("{\"a\":1}}");
        Sent(request).ShouldBe(["Content-Type: anything/at-all; x=y"]);
    }

    [Fact]
    public async Task a_chunked_post_is_decoded_and_re_chunked()
    {
        var (accepted, _, request) = Try(Form(false, "/graphql", "POST", ["Transfer-Encoding: Chunked"], after: "3\r\nab"), body: "c\r\n2\r\nde\r\n0\r\n\r\n");

        accepted.ShouldBeTrue();
        request!.Content!.Headers.ContentLength.ShouldBeNull();
        request.Headers.TransferEncoding.ShouldBeEmpty();
        (await BodyAsync(request)).ShouldBe("abcde");
    }

    [Fact]
    public async Task a_length_of_zero_is_an_empty_body()
    {
        var (accepted, _, request) = Try(Form(true, "/x", "POST", ["Content-Length: 0"]));

        accepted.ShouldBeTrue();
        request!.Content!.Headers.ContentLength.ShouldBe(0);
        (await BodyAsync(request)).ShouldBe("");
    }

    [Fact]
    public async Task a_get_with_a_content_type_and_no_body_keeps_its_content_type()
    {
        var (accepted, _, request) = Try(Form(true, "/x", "GET", ["Content-Type: application/json; charset=utf-8"]));

        accepted.ShouldBeTrue();
        Sent(request!).ShouldBe(["Content-Type: application/json; charset=utf-8"]);
        request!.Content!.Headers.ContentLength.ShouldBe(0);
        (await BodyAsync(request)).ShouldBe("");
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("identity")]
    [InlineData("GZIP")]
    public void a_body_may_be_gzipped_and_passes_encoded(string coding)
    {
        var (accepted, _, request) = Try(Form(true, "/x", "POST", ["Content-Length: 1", $"Content-Encoding: {coding}"], after: "x"));

        accepted.ShouldBeTrue();
        Sent(request!).ShouldBe([$"Content-Encoding: {coding}"]);
    }

    [Fact]
    public void an_expectation_is_consumed_and_never_sent()
    {
        var (accepted, target, request) = Try(Form(true, "/x", "POST", ["Expect: 100-Continue", "Content-Length: 1"], after: ""));

        accepted.ShouldBeTrue();
        target!.ExpectContinue.ShouldBeTrue();
        request!.Headers.ExpectContinue.ShouldBe(false);
        Sent(request).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- Headers

    [Fact]
    public void the_workspaces_credential_its_steering_and_hop_by_hop_headers_never_reach_the_request()
    {
        var (accepted, _, request) = Try(Form(false, "/x", "GET",
        [
            "Authorization: token workspace-secret",
            "authorization: Bearer second-secret",
            "Proxy-Authorization: Basic proxy-secret",
            "Proxy-Connection: keep-alive",
            "Connection: close, X-Nominated , x-also",
            "Connection: Content-Language",
            "X-Nominated: 1",
            "X-Also: 2",
            "Content-Language: en",
            "Keep-Alive: timeout=5",
            "TE: trailers",
            "Trailer: X",
            "Upgrade: h2c",
            "Expect: something-else",
            "X-Kept: yes",
        ]));

        accepted.ShouldBeTrue();
        Sent(request!).ShouldBe(["X-Kept: yes"]);
        request!.Headers.Authorization.ShouldBeNull();
        request.Headers.Host.ShouldBeNull();
        request.Content.ShouldBeNull();
    }

    [Fact]
    public void other_end_to_end_headers_pass_unchanged()
    {
        string[] headers =
        [
            "Accept: application/vnd.github.merge-info-preview+json, application/vnd.github.nebula-preview",
            "Accept-Encoding: gzip",
            "GraphQL-Features: merge_queue",
            "If-None-Match: W/\"abc\"",
            "Range: bytes=0-99",
            "Time-Zone: America/Denver",
            "User-Agent: GitHub CLI 2.105.0",
            "X-GitHub-Api-Version: 2022-11-28",
            "X-Twice: a",
            "X-Twice: b",
        ];

        var (accepted, _, request) = Try(Form(true, "/x", "GET", headers));

        accepted.ShouldBeTrue();
        Sent(request!).ShouldBe([.. headers.Order(StringComparer.Ordinal)]);
    }

    // ---------------------------------------------------------------- What is recorded

    [Theory]
    [InlineData("/repos/Octo/Hello/pulls", "octo/hello")]
    [InlineData("/repos/Octo/Hello", "octo/hello")]
    [InlineData("/repos/octo/hello.git/pulls", "octo/hello")]
    [InlineData("/repos/octo/hello?x=/y", "octo/hello")]
    [InlineData("/repos/octo", null)]
    [InlineData("/repos/octo/", null)]
    [InlineData("/repos//hello/x", null)]
    [InlineData("/repos/octo/.git", null)]
    [InlineData("/repos/oc%74o/hello/x", null)]
    [InlineData("/user", null)]
    [InlineData("/user/repos/octo/hello", null)]
    [InlineData("/x?y=/repos/octo/hello", null)]
    [InlineData("/Repos/octo/hello", null)]
    [InlineData("/graphql", null)]
    public void the_repository_is_the_one_the_path_names(string path, string? repository) =>
        Try(Form(true, path)).Target!.Repository.ShouldBe(repository, path);

    [Fact]
    public void a_name_too_long_to_be_one_names_no_repository()
    {
        Try(Form(true, $"/repos/octo/{new string('a', 100)}/x")).Target!.Repository.ShouldBe($"octo/{new string('a', 100)}");
        Try(Form(true, $"/repos/octo/{new string('a', 101)}/x")).Target!.Repository.ShouldBeNull();
        Try(Form(true, $"/repos/{new string('a', 101)}/hello/x")).Target!.Repository.ShouldBeNull();
    }

    [Theory]
    [InlineData("GET", "/repos/o/r", GitOperation.ApiRead)]
    [InlineData("HEAD", "/user", GitOperation.ApiRead)]
    [InlineData("POST", "/repos/o/r/pulls", GitOperation.ApiWrite)]
    [InlineData("PUT", "/repos/o/r/pulls/1/merge", GitOperation.ApiWrite)]
    [InlineData("PATCH", "/repos/o/r", GitOperation.ApiWrite)]
    [InlineData("DELETE", "/repos/o/r", GitOperation.ApiWrite)]
    [InlineData("POST", "/graphql", GitOperation.GraphQl)]
    [InlineData("GET", "/graphql?query=x", GitOperation.GraphQl)]
    [InlineData("POST", "/graphql/x", GitOperation.ApiWrite)]
    [InlineData("GET", "/x/graphql", GitOperation.ApiRead)]
    public void the_operation_is_read_from_the_method_and_the_path(string method, string path, GitOperation operation) =>
        Try(Form(true, path, method)).Target!.Operation.ShouldBe(operation);
}
