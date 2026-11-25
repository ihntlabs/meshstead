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
    [InlineData("GET /user?per_page=1 HTTP/1.1", "Host: api.example.com", true)]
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
    [InlineData("/repos/o/r/contents/a%20b")]
    [InlineData("/search/issues?q=repo%3Ao%2Fr+is%3Apr")]
    [InlineData("/repos/o/r/git/refs/heads%2Ffeature%2Fx")]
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

    public static readonly TheoryData<string, string, string[]> Refused = new()
    {
        { "another host in the target", "GET http://evil.example.com:443/user HTTP/1.1", [] },
        { "another host in Host, origin form", "GET /user HTTP/1.1", ["Host: evil.example.com"] },
        { "two Hosts in origin form", "GET /user HTTP/1.1", ["Host: api.example.com", "Host: api.example.com"] },
        { "port 80", "GET http://api.example.com:80/user HTTP/1.1", [] },
        { "userinfo", "GET http://user@api.example.com:443/user HTTP/1.1", [] },
        { "a .. segment", "GET http://api.example.com:443/a/../b HTTP/1.1", [] },
        { "an encoded .. segment", "GET http://api.example.com:443/a/%2E%2e/b HTTP/1.1", [] },
        { "two lengths", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: 1", "Content-Length: 1"] },
        { "both framings", "POST http://api.example.com:443/x HTTP/1.1", ["Content-Length: 1", "Transfer-Encoding: chunked"] },
        { "a cookie", "GET http://api.example.com:443/x HTTP/1.1", ["Cookie: a=b"] },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void anything_else_is_refused(string situation, string line, string[] headers)
    {
        Try(Head(line, headers)).Accepted.ShouldBeFalse(situation);
        ApiRequest.Refused.ShouldBe("the request is not one the signed route takes");
    }

    // ---------------------------------------------------------------- Methods and bodies

    [Fact]
    public async Task a_chunked_post_is_decoded_and_re_chunked()
    {
        var (accepted, _, request) = Try(Form(false, "/graphql", "POST", ["Transfer-Encoding: Chunked"], after: "3\r\nab"), body: "c\r\n2\r\nde\r\n0\r\n\r\n");

        accepted.ShouldBeTrue();
        request!.Content!.Headers.ContentLength.ShouldBeNull();
        request.Headers.TransferEncoding.ShouldBeEmpty();
        (await BodyAsync(request)).ShouldBe("abcde");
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

    // ---------------------------------------------------------------- What is recorded

    [Theory]
    [InlineData("/repos/Octo/Hello/pulls", "octo/hello")]
    [InlineData("/repos/octo/hello.git/pulls", "octo/hello")]
    [InlineData("/repos/octo", null)]
    [InlineData("/user", null)]
    public void the_repository_is_the_one_the_path_names(string path, string? repository) =>
        Try(Form(true, path)).Target!.Repository.ShouldBe(repository, path);
}
