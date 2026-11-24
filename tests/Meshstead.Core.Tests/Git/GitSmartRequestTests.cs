using System.Net;
using Meshstead.Connections;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The Git broker's smart-HTTP classifier (credential-brokered Git, Task 6): exactly the spec's four request rows are accepted -
/// fetch/push discovery and upload/receive-pack POST - each an HTTP/1.1 absolute-form <c>http://provider:443</c> request with no
/// userinfo or fragment, no encoded separators or dot segments, and no suffix. The one canonical HTTPS URI built from the validated
/// pieces is used for validation and forwarding; the audit repository is lowercase owner/repository without an optional .git while
/// the upstream path keeps what was requested. Caller Authorization/Cookie refuse the request; the workspace Host is replaced, not
/// rejected; Expect is consumed locally and never forwarded; the header allowlist passes Git-Protocol v2 and Accept-Encoding
/// unchanged. Everything else is dropped.
/// </summary>
public sealed class GitSmartRequestTests
{
    private const string Refused = "the request is not an allowlisted Git smart-HTTP operation";

    public static readonly TheoryData<string, string, string, string, GitOperation, bool, string> AcceptedRows = new()
    {
        // situation, request line, content headers, content type, operation, discovery, expected upstream URI
        {
            "fetch discovery",
            "GET http://github.com:443/Owner/Repo.git/info/refs?service=git-upload-pack HTTP/1.1",
            "",
            "",
            GitOperation.Fetch, true,
            "https://github.com/Owner/Repo.git/info/refs?service=git-upload-pack"
        },
        {
            "fetch",
            "POST http://github.com:443/Owner/Repo.git/git-upload-pack HTTP/1.1",
            "Content-Length: 42",
            "application/x-git-upload-pack-request",
            GitOperation.Fetch, false,
            "https://github.com/Owner/Repo.git/git-upload-pack"
        },
        {
            "push discovery",
            "GET http://github.com:443/Owner/Repo.git/info/refs?service=git-receive-pack HTTP/1.1",
            "",
            "",
            GitOperation.Push, true,
            "https://github.com/Owner/Repo.git/info/refs?service=git-receive-pack"
        },
        {
            "push",
            "POST http://github.com:443/Owner/Repo.git/git-receive-pack HTTP/1.1",
            "Transfer-Encoding: chunked",
            "application/x-git-receive-pack-request",
            GitOperation.Push, false,
            "https://github.com/Owner/Repo.git/git-receive-pack"
        },
    };

    [Theory]
    [MemberData(nameof(AcceptedRows))]
    public void the_four_documented_rows_are_accepted(
        string situation, string requestLine, string contentHeaders, string contentType,
        GitOperation operation, bool discovery, string expectedUpstream)
    {
        // Given one of the spec's four rows, with the headers Git itself sends
        var headers = new List<string>
        {
            "Host: github.com:443",
            "User-Agent: git/2.47.0",
            "Accept: */*",
            "Accept-Encoding: gzip",
            "Git-Protocol: version=2",
            "Pragma: no-cache",
        };
        if (contentType.Length > 0) headers.Add("Content-Type: " + contentType);
        if (contentHeaders.Length > 0) headers.Add(contentHeaders);

        // When it is classified
        var created = GitSmartRequest.TryCreate(Head(requestLine, headers.ToArray()), Stream.Null, Provider, out var target, out var request, out var refusal);

        // Then it is accepted with the provider, operation and discovery of the row
        created.ShouldBeTrue($"row: {situation}");
        refusal.ShouldBeNull();
        target.ShouldNotBeNull();
        var t = target!;
        t.Provider.ShouldBeSameAs(Provider);
        t.Operation.ShouldBe(operation);
        t.Discovery.ShouldBe(discovery);
        t.ExpectContinue.ShouldBeFalse();
        t.Repository.ShouldBe("owner/repo");

        // And the one canonical HTTPS URI serves validation and forwarding, the requested path kept
        t.UpstreamUri.ToString().ShouldBe(expectedUpstream);
        request.ShouldNotBeNull();
        request!.RequestUri.ShouldBe(t.UpstreamUri);

        // And the request is HTTP/1.1 exact with no workspace Host, Authorization, Cookie or Expect steering it
        request.Method.Method.ShouldBe(requestLine.Split(' ')[0]);
        request.Version.ShouldBe(HttpVersion.Version11);
        request.VersionPolicy.ShouldBe(HttpVersionPolicy.RequestVersionExact);
        request.Headers.Host.ShouldBeNull();
        request.Headers.Contains("Authorization").ShouldBeFalse();
        request.Headers.Contains("Cookie").ShouldBeFalse();
        request.Headers.Contains("Expect").ShouldBeFalse();
        request.Headers.Contains("Host").ShouldBeFalse();

        // And Git's protocol and representation headers pass unchanged
        ValueOf(request, "User-Agent").ShouldBe("git/2.47.0");
        ValueOf(request, "Accept").ShouldBe("*/*");
        ValueOf(request, "Git-Protocol").ShouldBe("version=2");
        ValueOf(request, "Pragma").ShouldBe("no-cache");
        ValueOf(request, "Accept-Encoding").ShouldBe("gzip");

        // And discovery has no content; a service POST carries the exact content type
        if (discovery)
        {
            request.Content.ShouldBeNull();
        }
        else
        {
            request.Content.ShouldNotBeNull();
            ContentValue(request!, "Content-Type").ShouldBe(contentType);
        }
    }

    [Fact]
    public void the_repository_audit_identity_drops_one_optional_git_suffix_and_lowercases()
    {
        // Given a discovery row whose repository ends in .git.git and an owner in capitals
        var head = Head("GET http://github.com:443/OWNER/repo.git.git/info/refs?service=git-upload-pack HTTP/1.1");

        // When it is classified
        GitSmartRequest.TryCreate(head, Stream.Null, Provider, out var target, out var request, out _).ShouldBeTrue();

        // Then one .git is dropped and the identity is lowercase, while the upstream path is exactly what was requested
        target!.Repository.ShouldBe("owner/repo.git");
        request!.RequestUri!.ToString().ShouldBe("https://github.com/OWNER/repo.git.git/info/refs?service=git-upload-pack");
    }

    [Fact]
    public void a_repository_without_git_suffix_is_the_identity_itself()
    {
        // Given a push POST row with a plain repository name
        var head = Head(
            "POST http://github.com:443/jeffcj/a-private-repo/git-receive-pack HTTP/1.1",
            "Content-Type: application/x-git-receive-pack-request",
            "Content-Length: 0");

        // When it is classified
        GitSmartRequest.TryCreate(head, Stream.Null, Provider, out var target, out _, out _).ShouldBeTrue();

        // Then the identity is the lowercase path it always was
        target!.Repository.ShouldBe("jeffcj/a-private-repo");
    }

    [Fact]
    public void a_workspace_host_is_replaced_not_rejected()
    {
        // Given a fetch row whose workspace Host names something else entirely
        var head = Head(
            "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1",
            "Host: attacker.example:443");

        // When it is classified
        GitSmartRequest.TryCreate(head, Stream.Null, Provider, out var target, out var request, out var refusal).ShouldBeTrue();

        // Then the request is accepted and the upstream request carries no workspace Host at all: the provider's URI supplies it
        refusal.ShouldBeNull();
        request!.Headers.Host.ShouldBeNull();
        target!.UpstreamUri.Host.ShouldBe("github.com");
    }

    [Fact]
    public void headers_outside_the_allowlist_are_dropped_not_forwarded()
    {
        // Given a fetch row carrying steering and junk headers a Git request never needs
        var head = Head(
            "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1",
            "Host: github.com:443",
            "Connection: keep-alive",
            "Upgrade: h2c",
            "Proxy-Authorization: Basic d29ya3NwYWNlOnM=",
            "Referer: http://evil.example/",
            "X-Anything: value",
            "Content-Type: application/x-git-upload-pack-request",
            "Content-Length: 4");

        // When it is classified
        GitSmartRequest.TryCreate(head, Stream.Null, Provider, out _, out var request, out var refusal).ShouldBeTrue();

        // Then the request is accepted without a single one of them
        refusal.ShouldBeNull();
        foreach (var name in new[] { "Connection", "Upgrade", "Proxy-Authorization", "Referer", "X-Anything", "Host" })
            request!.Headers.Contains(name).ShouldBeFalse();
    }

    [Fact]
    public void accept_encoding_passes_unchanged_even_as_a_list()
    {
        // Given a fetch discovery row whose Accept-Encoding is a coding list, as Git sends it
        var head = Head(
            "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1",
            "Accept-Encoding: gzip, deflate");

        // When it is classified
        GitSmartRequest.TryCreate(head, Stream.Null, Provider, out _, out var request, out _).ShouldBeTrue();

        // Then the exact string crosses the boundary; the response is never transparently decoded
        ValueOf(request!, "Accept-Encoding").ShouldBe("gzip, deflate");
    }

    [Fact]
    public void expect_100_continue_is_consumed_locally_and_never_forwarded()
    {
        // Given a push POST row that asks the workspace side for a 100-continue
        var head = Head(
            "POST http://github.com:443/owner/repo/git-receive-pack HTTP/1.1",
            "Content-Type: application/x-git-receive-pack-request",
            "Content-Length: 9",
            "Expect: 100-continue");

        // When it is classified
        GitSmartRequest.TryCreate(head, Stream.Null, Provider, out var target, out var request, out _).ShouldBeTrue();

        // Then the target remembers the local expectation and the upstream request pins the flag off with no Expect header
        target!.ExpectContinue.ShouldBeTrue();
        request!.Headers.Contains("Expect").ShouldBeFalse();
        request!.Headers.NonValidated.Contains("Expect").ShouldBeFalse();
        request!.Headers.ExpectContinue.ShouldBe(false);        request.Content!.Headers.ContentLength.ShouldBe(9);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("identity")]
    public void content_encoding_gzip_and_identity_pass_unchanged(string coding)
    {
        // Given a fetch POST row with a content coding Git really sends
        var head = Head(
            "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1",
            "Content-Type: application/x-git-upload-pack-request",
            "Content-Encoding: " + coding,
            "Content-Length: 11");

        // When it is classified
        GitSmartRequest.TryCreate(head, Stream.Null, Provider, out var target, out var request, out var refusal).ShouldBeTrue();

        // Then the coding is accepted and forwarded as the exact header, its bytes passing unchanged
        refusal.ShouldBeNull();
        ContentValue(request!, "Content-Encoding").ShouldBe(coding);
        request!.Content!.Headers.ContentLength.ShouldBe(11);
        target!.Discovery.ShouldBeFalse();
    }

    [Fact]
    public void a_content_length_body_and_a_chunked_body_are_both_valid_framing()
    {
        // Given two fetch POST rows, one length-framed and one final-sole chunked
        var byLength = Head(
            "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1",
            "Content-Type: application/x-git-upload-pack-request",
            "Content-Length: 7");
        var byChunked = Head(
            "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1",
            "Content-Type: application/x-git-upload-pack-request",
            "Transfer-Encoding: chunked");

        // When they are classified
        GitSmartRequest.TryCreate(byLength, Stream.Null, Provider, out _, out var lengthRequest, out _).ShouldBeTrue();
        GitSmartRequest.TryCreate(byChunked, Stream.Null, Provider, out _, out var chunkedRequest, out _).ShouldBeTrue();

        // Then both carry content: the length one knows its size, the chunked one is decoded and re-chunked by the HTTP stack
        lengthRequest!.Content!.Headers.ContentLength.ShouldBe(7);
        chunkedRequest!.Content.ShouldNotBeNull();
        chunkedRequest.Content.Headers.ContentLength.ShouldBeNull();
    }

    [Fact]
    public void a_very_large_declared_length_is_accepted_without_a_cap()
    {
        // Given a fetch POST row declaring a body far larger than any buffer
        var head = Head(
            "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1",
            "Content-Type: application/x-git-upload-pack-request",
            "Content-Length: 999999999999");

        // When it is classified
        GitSmartRequest.TryCreate(head, Stream.Null, Provider, out _, out var request, out var refusal).ShouldBeTrue();

        // Then the framing is valid: bodies stream, nothing is sized by this number
        refusal.ShouldBeNull();
        request!.Content!.Headers.ContentLength.ShouldBe(999999999999);
    }

    [Fact]
    public async Task a_head_read_from_bytes_classifies_through_the_one_canonical_uri()
    {
        // Given the exact bytes a workspace Git writes for a push discovery, coalesced with nothing
        var raw = "GET http://github.com:443/jeffcj/a-private-repo.git/info/refs?service=git-receive-pack HTTP/1.1\r\n"u8.ToArray();
        var end = "Host: github.com:443\r\nUser-Agent: git/2.47.0\r\nGit-Protocol: version=2\r\n\r\n"u8.ToArray();
        var bytes = raw.Concat(end).ToArray();

        // When the reader and classifier run
        var head = await GitRequestHeadReader.ReadAsync(new MemoryStream(bytes), TimeSpan.FromSeconds(10), TimeProvider.System, CancellationToken.None);
        head.ShouldNotBeNull();
        var created = GitSmartRequest.TryCreate(head!, Stream.Null, Provider, out var target, out var request, out _);

        // Then the row is a push discovery for the lowercased repository over the canonical HTTPS URI
        created.ShouldBeTrue();
        target!.Operation.ShouldBe(GitOperation.Push);
        target.Discovery.ShouldBeTrue();
        target.Repository.ShouldBe("jeffcj/a-private-repo");
        request!.RequestUri!.ToString().ShouldBe("https://github.com/jeffcj/a-private-repo.git/info/refs?service=git-receive-pack");
    }

    [Fact]
    public void a_pipelined_second_request_after_a_discovery_is_refused()
    {
        // Given a discovery row whose over-read already holds the bytes of a second request
        var pipelined = "GET http://github.com:443/other/repo/info/refs?service=git-upload-pack HTTP/1.1\r\n\r\n"u8.ToArray();
        var head = Head(
            "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1",
            Array.Empty<string>(),
            pipelined);

        // When it is classified
        var created = GitSmartRequest.TryCreate(head, Stream.Null, Provider, out _, out _, out var refusal);

        // Then it is refused: one workspace connection carries exactly one request
        created.ShouldBeFalse();
        refusal.ShouldBe(Refused);
    }

    [Theory]
    [MemberData(nameof(RefusedRows))]
    public void anything_but_the_four_rows_is_refused(string situation, string requestLine, string[] headers)
    {
        // Given a request that breaks one rule of the allowlist: {situation}
        // When it is classified
        var created = GitSmartRequest.TryCreate(Head(requestLine, headers), Stream.Null, Provider, out var target, out var request, out var refusal);

        // Then it is refused with the fixed sentence: no request text echoed, nothing to attach a credential to
        created.ShouldBeFalse(situation);
        target.ShouldBeNull();
        request.ShouldBeNull();
        refusal.ShouldBe(Refused);
    }

    public static readonly TheoryData<string, string, string[]> RefusedRows = new()
    {
        // The method and row shape
        { "a HEAD on the discovery path", "HEAD http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a PUT on a service path", "PUT http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length: 4") },
        { "a GET on a service path", "GET http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length: 4") },
        { "a POST on the discovery path", "POST http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "OPTIONS", "OPTIONS http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },

        // The discovery query
        { "a discovery with no query", "GET http://github.com:443/owner/repo/info/refs HTTP/1.1", [] },
        { "a discovery with a wrong service", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-packx HTTP/1.1", [] },
        { "a discovery with the other service", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack2 HTTP/1.1", [] },
        { "a discovery with an extra parameter", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack&x=1 HTTP/1.1", [] },
        { "a discovery with an encoded separator in the query", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-%70ack HTTP/1.1", [] },
        { "a POST with a query", "POST http://github.com:443/owner/repo/git-upload-pack?x=1 HTTP/1.1", Post("Content-Length: 4") },
        { "a POST with an empty query", "POST http://github.com:443/owner/repo/git-upload-pack? HTTP/1.1", Post("Content-Length: 4") },

        // The path
        { "a suffix after refs", "GET http://github.com:443/owner/repo/info/refs/extra?service=git-upload-pack HTTP/1.1", [] },
        { "a suffix after the service", "POST http://github.com:443/owner/repo/git-upload-pack/extra HTTP/1.1", Post("Content-Length: 4") },
        { "an owner alone", "GET http://github.com:443/owner/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "an extra segment before refs", "GET http://github.com:443/owner/repo/extra/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a dot segment", "GET http://github.com:443/owner/./info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a dotdot segment as the repository", "GET http://github.com:443/owner/../info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "an empty segment", "GET http://github.com:443//repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "an encoded separator in the path", "GET http://github.com:443/ow%6eer/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "an encoded dotdot in the path", "GET http://github.com:443/owner/%2e%2e/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a NUL escape in the path", "GET http://github.com:443/owner/repo%00.git/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a character outside the name grammar", "GET http://github.com:443/own~er/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a backslash in the path", "GET http://github.com:443/own\\er/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a repository that is only .git", "GET http://github.com:443/owner/.git/info/refs?service=git-upload-pack HTTP/1.1", [] },

        // The origin
        { "an uppercase host", "GET http://GITHUB.COM:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a trailing-dot host", "GET http://github.com.:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a look-alike host", "GET http://github.com.evil.example:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "the provider's API host", "GET http://api.github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a wrong port", "GET http://github.com:8443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "the plain port", "GET http://github.com:80/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a leading-zero port", "GET http://github.com:0443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "no port at all", "GET http://github.com/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "userinfo in the authority", "GET http://user:pass@github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },
        { "a fragment", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack#x HTTP/1.1", [] },
        { "an https target", "GET https://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", [] },

        // The version
        { "HTTP/1.0", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.0", [] },
        { "HTTP/1.2", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.2", [] },

        // Workspace credentials never cross, in either direction
        { "a caller Authorization header", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", ["Authorization: Bearer workspace-token"] },
        { "a caller authorization header, lowercase", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", ["authorization: Bearer workspace-token"] },
        { "a caller Cookie header", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", ["Cookie: session=workspace"] },

        // Discovery carries no body
        { "a discovery with a content length", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", ["Content-Length: 0"] },
        { "a discovery with a transfer coding", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", ["Transfer-Encoding: chunked"] },
        { "a discovery with a content type", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", ["Content-Type: application/x-git-upload-pack-request"] },
        { "a discovery with a content coding", "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1", ["Content-Encoding: gzip"] },

        // POST framing: exactly one valid Content-Length or a final sole chunked
        { "a POST with conflicting framing", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length: 4", "Transfer-Encoding: chunked") },
        { "a POST with two equal content lengths", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length: 4", "Content-Length: 4") },
        { "a POST with a non-numeric content length", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length: abc") },
        { "a POST with a signed content length", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length: +4") },
        { "a POST with a decimal content length", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length: 4.5") },
        { "a POST with an empty content length", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length:") },
        { "a POST with no framing at all", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post() },
        { "a POST with a gzip transfer coding", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: gzip") },
        { "a POST with identity transfer coding", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: identity") },
        { "a POST with a transfer coding list", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: gzip, chunked") },
        { "a POST with chunked not final", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: chunked, identity") },
        { "a POST with two transfer encoding lines", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: chunked", "Transfer-Encoding: chunked") },
        { "a POST with a parametrized transfer coding", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: chunked;foo=bar") },

        // POST content type and coding
        { "a POST with no content type", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Framed() },
        { "a POST with the response media type", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Framed("Content-Type: application/x-git-upload-pack-response") },
        { "a POST with a parametrized content type", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Framed("Content-Type: application/x-git-upload-pack-request; charset=binary") },
        { "a POST with the other service's content type", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Framed("Content-Type: application/x-git-receive-pack-request") },
        { "a POST with two content types", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Content-Length: 4", "Content-Type: application/x-git-upload-pack-request", "Content-Type: application/x-git-upload-pack-request") },
        { "a POST with a deflate content coding", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: chunked", "Content-Encoding: deflate") },
        { "a POST with a brotli content coding", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: chunked", "Content-Encoding: br") },
        { "a POST with a content coding list", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: chunked", "Content-Encoding: gzip, identity") },
        { "a POST with two content coding lines", "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1", Post("Transfer-Encoding: chunked", "Content-Encoding: gzip", "Content-Encoding: gzip") },
    };

    /// <summary>A POST with valid length framing and no content type: the row's own header is the only content defect.</summary>
    private static string[] Framed(params string[] headers) =>
        ["Host: github.com:443", "Content-Length: 4", .. headers];

    private static string[] Post(params string[] headers) =>
        ["Host: github.com:443", "Content-Type: application/x-git-upload-pack-request", .. headers];

    private static GitRequestHead Head(string requestLine, params string[] headerLines) => Head(requestLine, headerLines, []);

    private static GitRequestHead Head(string requestLine, string[] headerLines, byte[] after)
    {
        var parts = requestLine.Split(' ');
        var headers = headerLines.Select(ParseHeader).ToList();
        return new GitRequestHead(parts[0], parts[1], parts[2], headers, after);
    }

    private static KeyValuePair<string, string> ParseHeader(string line)
    {
        var colon = line.IndexOf(':');
        return new KeyValuePair<string, string>(line[..colon], line[(colon + 1)..].TrimStart(' '));
    }

    private static string ValueOf(HttpRequestMessage request, string name)
    {
        // NonValidated: the raw string as forwarded, never re-split or re-formatted.
        request.Headers.NonValidated.TryGetValues(name, out var values).ShouldBeTrue();
        return values.ToString();
    }

    private static string ContentValue(HttpRequestMessage request, string name)
    {
        request.Content!.Headers.NonValidated.TryGetValues(name, out var values).ShouldBeTrue();
        return values.ToString();
    }

    /// <summary>A Git provider with every knob at its canonical value.</summary>
    private static readonly GitKind Provider = new("github", "github.com");

    private sealed class GitKind(string id, string host) : IGitConnectionKind
    {
        public string Id => id;
        public string DisplayName => "";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => [host];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => host;
        public string HttpsRemotePrefix => $"https://{host}/";
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }
}
