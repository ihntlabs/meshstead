using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>
/// The two search adapters: exactly what each sends, how each reads its service's answer, and what each makes of a
/// failure. A stub handler stands in for the network, records every request and serves a fixture. The key is made up and
/// split in the source, so that it is not itself a key in the repository.
/// </summary>
public class SearchAdapterTests
{
    private const string Key = "fake-" + "brave-key-0123456789";
    private const string UserAgent = "Meshstead-web_search/1.0";

    // A query with every character that could split or end a query string if it were not escaped.
    private const string Query = "black friday & deals #1+2";
    private const string EscapedQuery = "black%20friday%20%26%20deals%20%231%2B2";

    private const string BraveFixture = """
        {"type":"search","query":{"original":"x"},"web":{"type":"search","results":[
          {"title":"First <strong>result</strong>","url":"https://a.example/one","description":"The first &amp; best.","age":"2 days"},
          {"title":"Second","url":"https://b.example/two","description":"Another one."}
        ]}}
        """;

    private const string SearxngFixture = """
        {"query":"x","number_of_results":2,"results":[
          {"url":"https://a.example/one","title":"First result","content":"The first one.","engine":"duckduckgo"},
          {"url":"https://b.example/two","title":"Second","content":"Another one.","engine":"brave"}
        ]}
        """;

    // One hit in each service's shape: either adapter reads it as one hit.
    private const string BothShapes = """
        {"results":[{"title":"t","url":"https://a.example/","content":"c"}],"web":{"results":[{"title":"t","url":"https://a.example/","description":"c"}]}}
        """;

    [Fact]
    public async Task brave_sends_exactly_the_query_count_key_accept_and_user_agent()
    {
        var stub = SearchStub.Json(BraveFixture);

        await new BraveSearch().SearchAsync(Query, 7, new SearchAccess(null, Key), stub.Invoker, TestContext.Current.CancellationToken);

        var sent = stub.Sent.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Get);
        sent.Url.ShouldBe($"https://api.search.brave.com/res/v1/web/search?q={EscapedQuery}&count=7");
        sent.Headers.ShouldBe(new Dictionary<string, string>
        {
            ["X-Subscription-Token"] = Key,
            ["Accept"] = "application/json",
            ["User-Agent"] = UserAgent,
        }, ignoreOrder: true);
        sent.Body.ShouldBeNull();
    }

    [Theory]
    [InlineData("http://searx.test/sx")]
    [InlineData("http://searx.test/sx/")]
    public async Task searxng_sends_exactly_the_query_and_json_format_under_its_path_prefix(string server)
    {
        var stub = SearchStub.Json(SearxngFixture);

        // A key in the access is never SearXNG's to send.
        await new SearxngSearch().SearchAsync(Query, 7, new SearchAccess(server, Key), stub.Invoker, TestContext.Current.CancellationToken);

        var sent = stub.Sent.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Get);
        sent.Url.ShouldBe($"http://searx.test/sx/search?q={EscapedQuery}&format=json");
        sent.Headers.ShouldBe(new Dictionary<string, string>
        {
            ["Accept"] = "application/json",
            ["User-Agent"] = UserAgent,
        }, ignoreOrder: true);
        sent.Body.ShouldBeNull();
    }

    [Fact]
    public async Task brave_reads_title_address_and_description()
    {
        var stub = SearchStub.Json(BraveFixture);

        var answer = await new BraveSearch().SearchAsync(Query, 5, new SearchAccess(null, Key), stub.Invoker, TestContext.Current.CancellationToken);

        answer.Fault.ShouldBeNull();
        // As the service gave them: shaping them is SearchHits' job.
        answer.Hits.ShouldBe([
            new SearchHit("First <strong>result</strong>", "https://a.example/one", "The first &amp; best."),
            new SearchHit("Second", "https://b.example/two", "Another one."),
        ]);
    }

    [Fact]
    public async Task searxng_reads_title_address_and_content()
    {
        var stub = SearchStub.Json(SearxngFixture);

        var answer = await new SearxngSearch().SearchAsync(Query, 5, new SearchAccess("http://searx.test", null), stub.Invoker, TestContext.Current.CancellationToken);

        answer.Fault.ShouldBeNull();
        answer.Hits.ShouldBe([
            new SearchHit("First result", "https://a.example/one", "The first one."),
            new SearchHit("Second", "https://b.example/two", "Another one."),
        ]);
    }

    [Theory]
    [InlineData("brave", """{"type":"search","query":{"original":"x"}}""")]
    [InlineData("brave", """{"type":"search","web":{"type":"search","results":[]}}""")]
    [InlineData("searxng", """{"query":"x","number_of_results":0,"results":[]}""")]
    public async Task an_answer_with_no_results_is_an_empty_list(string kind, string json)
    {
        var answer = await SearchAsync(kind, SearchStub.Json(json));

        answer.Fault.ShouldBeNull();
        answer.Hits.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("brave", "301", SearchFault.Unreadable)]
    [InlineData("searxng", "302", SearchFault.Unreadable)]
    [InlineData("brave", "307", SearchFault.Unreadable)]
    [InlineData("searxng", "308", SearchFault.Unreadable)]
    [InlineData("brave", "401", SearchFault.KeyRefused)]
    [InlineData("searxng", "401", SearchFault.KeyRefused)]
    [InlineData("brave", "403", SearchFault.KeyRefused)]
    [InlineData("searxng", "403", SearchFault.FormatOff)]
    [InlineData("brave", "402", SearchFault.Limit)]
    [InlineData("searxng", "429", SearchFault.Limit)]
    [InlineData("brave", "429", SearchFault.Limit)]
    [InlineData("brave", "500", SearchFault.Down)]
    [InlineData("searxng", "502", SearchFault.Down)]
    [InlineData("brave", "503", SearchFault.Down)]
    [InlineData("searxng", "408", SearchFault.Down)]
    [InlineData("brave", "connection failure", SearchFault.Down)]
    [InlineData("searxng", "connection failure", SearchFault.Down)]
    [InlineData("brave", "timeout", SearchFault.Down)]
    [InlineData("searxng", "timeout", SearchFault.Down)]
    [InlineData("brave", "400", SearchFault.Unreadable)]
    [InlineData("searxng", "404", SearchFault.Unreadable)]
    [InlineData("brave", "418", SearchFault.Unreadable)]
    [InlineData("brave", "not json", SearchFault.Unreadable)]
    [InlineData("searxng", "not json", SearchFault.Unreadable)]
    [InlineData("brave", "wrong shape", SearchFault.Unreadable)]
    [InlineData("searxng", "wrong shape", SearchFault.Unreadable)]
    [InlineData("brave", "results not a list", SearchFault.Unreadable)]
    [InlineData("searxng", "results not a list", SearchFault.Unreadable)]
    [InlineData("searxng", "no results", SearchFault.Unreadable)]
    public async Task each_answer_maps_to_its_fault(string kind, string answer, SearchFault fault)
    {
        var stub = answer switch
        {
            "connection failure" => new SearchStub((_, _) => throw new HttpRequestException("connection refused")),
            // What SocketsHttpHandler throws when its own connect timeout runs out: a cancel the caller never asked for.
            "timeout" => new SearchStub((_, _) => throw new TaskCanceledException("connect timed out", new TimeoutException())),
            "not json" => SearchStub.Json("<html><body>Hello</body></html>"),
            "wrong shape" => SearchStub.Json("""["a","b"]"""),
            "results not a list" => SearchStub.Json(kind == "brave" ? """{"web":{"results":{"a":1}}}""" : """{"results":"a"}"""),
            "no results" => SearchStub.Json("""{"query":"x"}"""),
            // A body either adapter would read as a hit, so a row fails if its status is not honoured.
            _ => SearchStub.Status((HttpStatusCode)int.Parse(answer), BothShapes),
        };

        var result = await SearchAsync(kind, stub);

        result.Fault.ShouldBe(fault);
        result.Hits.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("brave")]
    [InlineData("searxng")]
    public async Task an_answer_over_a_megabyte_decompressed_is_unreadable(string kind)
    {
        // Results, then white space after the closing brace: JSON that reads perfectly well from its first megabyte alone.
        var json = BothShapes + new string(' ', 1_100_000);
        var stub = SearchStub.Gzip(json, out var wireBytes);
        wireBytes.ShouldBeLessThan(1024 * 1024 / 100, "the body is small on the wire; only its decompressed size is over the cap");

        var answer = await SearchAsync(kind, stub);

        answer.Fault.ShouldBe(SearchFault.Unreadable);
        answer.Hits.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("brave")]
    [InlineData("searxng")]
    public async Task a_compressed_answer_under_a_megabyte_is_read(string kind)
    {
        var json = BothShapes + new string(' ', 1_000_000);

        var answer = await SearchAsync(kind, SearchStub.Gzip(json, out _));

        answer.Fault.ShouldBeNull();
        answer.Hits.ShouldBe([new SearchHit("t", "https://a.example/", "c")]);
    }

    [Theory]
    [InlineData("brave", 400)]
    [InlineData("brave", 401)]
    [InlineData("searxng", 403)]
    [InlineData("brave", 404)]
    [InlineData("searxng", 429)]
    [InlineData("brave", 500)]
    [InlineData("searxng", 503)]
    [InlineData("brave", 302)]
    public async Task an_error_body_is_never_in_the_answer(string kind, int status)
    {
        // A service can echo the key, and the query, back in its error.
        var echo = $$$"""{"error":"bad token {{{Key}}} for {{{Query}}}","results":[{"title":"{{{Key}}}","url":"https://a.example/{{{Key}}}","content":"{{{Query}}}"}],"web":{"results":[{"title":"{{{Key}}}","url":"https://a.example/{{{Key}}}","description":"{{{Query}}}"}]}}""";
        var stub = SearchStub.Status((HttpStatusCode)status, echo);

        var answer = await SearchAsync(kind, stub);

        answer.Fault.ShouldNotBeNull();
        answer.Hits.ShouldBeEmpty();
        var printed = answer + "\n" + JsonSerializer.Serialize(answer);
        printed.ShouldNotContain(Key);
        printed.ShouldNotContain(Query);
        stub.BodyBytesRead.ShouldBe(0, "an error body is never read");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fake-key\r\nX-Room: 1")]
    public async Task brave_without_a_usable_key_sends_nothing(string? key)
    {
        var stub = SearchStub.Json(BraveFixture);

        var answer = await new BraveSearch().SearchAsync(Query, 5, new SearchAccess(null, key), stub.Invoker, TestContext.Current.CancellationToken);

        answer.Fault.ShouldBe(SearchFault.KeyRefused);
        stub.Sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("searx.test")]
    [InlineData("ftp://searx.test/")]
    public async Task searxng_without_a_usable_address_sends_nothing(string? server)
    {
        var stub = SearchStub.Json(SearxngFixture);

        var answer = await new SearxngSearch().SearchAsync(Query, 5, new SearchAccess(server, null), stub.Invoker, TestContext.Current.CancellationToken);

        answer.Fault.ShouldBe(SearchFault.Down);
        stub.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task searxng_never_sends_a_name_password_query_or_fragment_from_its_address()
    {
        var stub = SearchStub.Json(SearxngFixture);

        await new SearxngSearch().SearchAsync(Query, 5, new SearchAccess("http://name:secret-pass@searx.test:8080/sx?a=1#f", null),
            stub.Invoker, TestContext.Current.CancellationToken);

        stub.Sent.ShouldHaveSingleItem().Url.ShouldBe($"http://searx.test:8080/sx/search?q={EscapedQuery}&format=json");
    }

    [Fact]
    public async Task the_callers_cancel_stays_a_cancel()
    {
        using var cts = new CancellationTokenSource();
        var stub = new SearchStub(async (_, ct) =>
        {
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("unreachable");
        });

        await Should.ThrowAsync<OperationCanceledException>(
            () => new BraveSearch().SearchAsync(Query, 5, new SearchAccess(null, Key), stub.Invoker, cts.Token));
    }

    [Fact]
    public void the_access_never_prints_its_key()
    {
        var access = new SearchAccess("http://searx.test", Key);

        access.ToString().ShouldNotContain(Key);
        access.ToString().ShouldContain("http://searx.test");
    }

    private static Task<SearchAnswer> SearchAsync(string kind, SearchStub stub) => kind switch
    {
        "brave" => new BraveSearch().SearchAsync(Query, 5, new SearchAccess(null, Key), stub.Invoker, TestContext.Current.CancellationToken),
        "searxng" => new SearxngSearch().SearchAsync(Query, 5, new SearchAccess("http://searx.test", null), stub.Invoker, TestContext.Current.CancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

/// <summary>What a search adapter sent: its method, its full address, every header (name to value) and any body.</summary>
internal sealed record SentSearch(HttpMethod Method, string Url, Dictionary<string, string> Headers, string? Body);

/// <summary>
/// An <see cref="HttpMessageHandler"/> that records every request and answers with <c>answer</c>. It counts how many bytes
/// of an answer's body were read, so a test can show that an error body never is.
/// </summary>
internal sealed class SearchStub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    private int _bodyBytesRead;

    public List<SentSearch> Sent { get; } = [];

    public int BodyBytesRead => Volatile.Read(ref _bodyBytesRead);

    public HttpMessageInvoker Invoker => new(this, disposeHandler: false);

    public static SearchStub Json(string json) => Status(HttpStatusCode.OK, json);

    /// <summary>An answer of <paramref name="status"/> with <paramref name="body"/> as JSON, its reads counted.</summary>
    public static SearchStub Status(HttpStatusCode status, string body)
    {
        SearchStub? stub = null;
        stub = new((_, _) =>
        {
            var counted = new CountedStream(new MemoryStream(Encoding.UTF8.GetBytes(body)), n => Interlocked.Add(ref stub!._bodyBytesRead, n));
            var content = new StreamContent(counted);
            content.Headers.ContentType = new("application/json");
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        });
        return stub;
    }

    /// <summary>
    /// A 200 whose body is <paramref name="json"/> gzipped, handed back decompressed, as a handler with automatic
    /// decompression hands it back. <paramref name="wireBytes"/> is its size as sent.
    /// </summary>
    public static SearchStub Gzip(string json, out int wireBytes)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(json));
        var bytes = packed.ToArray();
        wireBytes = bytes.Length;
        return new((_, _) =>
        {
            var content = new StreamContent(new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress));
            content.Headers.ContentType = new("application/json");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Sent.Add(new SentSearch(
            request.Method,
            request.RequestUri!.AbsoluteUri,
            request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value)),
            request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
        return await answer(request, ct);
    }

    /// <summary>A read-only stream over <c>inner</c> that reports each read's byte count.</summary>
    private sealed class CountedStream(Stream inner, Action<int> counted) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Count(await inner.ReadAsync(buffer, ct));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        private int Count(int n)
        {
            counted(n);
            return n;
        }
    }
}
