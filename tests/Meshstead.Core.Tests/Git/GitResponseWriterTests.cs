using System.Net;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The broker's response writer (credential-brokered Git, Task 7): one upstream response becomes one honest HTTP/1.1 answer to the
/// workspace. Status and end-to-end headers pass, hop-by-hop headers and close-delimited framing never appear, and every final
/// response says <c>Connection: close</c>. A declared length is preserved exactly and read exactly; a chunked response is re-chunked
/// with its terminating zero only after a clean end; a body with neither framing is a fixed 502, never a close that would look
/// complete. A same-provider <c>Location</c> is rewritten to the workspace transport prefix so Git's follow-up is checked and
/// signed afresh; an off-provider one passes unchanged. Truncation aborts before complete framing.
/// </summary>
public sealed class GitResponseWriterTests
{
    private const string Host = "git.writer.test";
    private static readonly Uri Upstream = new($"https://{Host}/octo/repo/info/refs?service=git-upload-pack");

    private static GitResponseWriter Writer(TimeProvider? time = null, TimeSpan? idle = null) =>
        new(Host, time ?? TimeProvider.System, idle ?? TimeSpan.FromMinutes(1));

    private static HttpResponseMessage Response(HttpStatusCode status, string body, Action<HttpResponseMessage>? adjust = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.ASCII) };
        adjust?.Invoke(response);
        return response;
    }

    private static int Occurrences(string text, string of) => text.Split(of, StringSplitOptions.None).Length - 1;

    private static async Task<string> WriteAsync(HttpResponseMessage response, GitResponseWriter? writer = null)
    {
        var bytes = await WriteToBytesAsync(response, writer);
        return Encoding.ASCII.GetString(bytes);
    }

    /// <summary>The written bytes: the only honest form when the body is not ASCII.</summary>
    private static async Task<byte[]> WriteToBytesAsync(HttpResponseMessage response, GitResponseWriter? writer = null)
    {
        using var target = new MemoryStream();
        await (writer ?? Writer()).WriteAsync(response, Upstream, target, CancellationToken.None);
        return target.ToArray();
    }

    [Fact]
    public async Task the_status_line_and_end_to_end_headers_pass_and_the_final_response_says_connection_close()
    {
        using var response = Response(HttpStatusCode.OK, "hello");
        response.Headers.TryAddWithoutValidation("X-Git-Result", "ok");
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-git-upload-pack-result");

        var written = await WriteAsync(response);

        written.ShouldBe(
            "HTTP/1.1 200 OK\r\n" +
            "X-Git-Result: ok\r\n" +
            "Content-Type: application/x-git-upload-pack-result\r\n" +
            "Content-Length: 5\r\n" +
            "Connection: close\r\n" +
            "\r\n" +
            "hello");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task an_upstream_401_or_403_passes_through_unchanged(HttpStatusCode status)
    {
        using var response = Response(status, "bad credentials");

        var written = await WriteAsync(response);

        written.ShouldStartWith($"HTTP/1.1 {(int)status}");
        written.ShouldContain("\r\n\r\nbad credentials");
        written.ShouldContain("Connection: close\r\n");
    }

    [Fact]
    public async Task hop_by_hop_headers_are_never_written()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekStream(Encoding.ASCII.GetBytes("x"))),
        };
        response.Headers.TryAddWithoutValidation("Connection", "keep-alive");
        response.Headers.TryAddWithoutValidation("Keep-Alive", "timeout=5");
        response.Headers.TryAddWithoutValidation("Proxy-Authenticate", "Basic realm=\"x\"");
        response.Headers.TransferEncoding.ParseAdd("chunked");
        response.Headers.TransferEncodingChunked = true;
        response.Headers.TryAddWithoutValidation("Trailer", "X-End");
        response.Headers.TryAddWithoutValidation("Upgrade", "h2c");
        response.Headers.TryAddWithoutValidation("TE", "gzip");

        var written = await WriteAsync(response);

        var head = written.Split("\r\n\r\n")[0];
        head.ShouldNotContain("Connection: keep-alive");
        head.ShouldNotContain("Keep-Alive:");
        head.ShouldNotContain("Proxy-Authenticate:");
        head.ShouldNotContain("Trailer:");
        head.ShouldNotContain("Upgrade:");
        head.ShouldNotContain("TE:");
        // The upstream's Transfer-Encoding value is gone; the writer's own chunked framing is the only one.
        head.ShouldNotContain("chunked, keep-alive");
        Occurrences(head, "Transfer-Encoding:").ShouldBe(1);
        head.ShouldContain("Transfer-Encoding: chunked\r\n");
        head.ShouldEndWith("Connection: close");
    }

    [Fact]
    public async Task connection_nominated_hop_by_hop_headers_are_never_written()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekStream(Encoding.ASCII.GetBytes("x"))),
        };
        response.Content.Headers.TryAddWithoutValidation("Content-Length", "1");
        // A Connection header nominates further header names as hop-by-hop: every one of them is
        // stripped, from the response headers and from the content headers alike. Another header's
        // value nominates nothing; only the Connection header's tokens do.
        response.Headers.TryAddWithoutValidation("Connection", "X-Hop, X-Other, X-CHop");
        response.Headers.TryAddWithoutValidation("X-Hop", "provider-only-metadata");
        response.Headers.TryAddWithoutValidation("X-Other", "more-metadata");
        response.Headers.TryAddWithoutValidation("X-Stay", "ok");
        response.Headers.TryAddWithoutValidation("X-Nom", "X-Hop");
        response.Content.Headers.TryAddWithoutValidation("X-CHop", "content-metadata");

        var written = await WriteAsync(response);

        var head = written.Split("\r\n\r\n")[0];
        head.ShouldNotContain("X-Hop:");
        head.ShouldNotContain("X-Other:");
        head.ShouldNotContain("X-CHop:");
        head.ShouldContain("X-Stay: ok");
        head.ShouldContain("X-Nom: X-Hop");
        head.ShouldEndWith("Connection: close");
    }

    [Fact]
    public async Task a_chunked_response_is_rechunked_with_a_terminating_zero_only_after_a_clean_end()
    {
        var content = new StreamContent(new NonSeekStream(Encoding.ASCII.GetBytes("pack-data-here")));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-git-upload-pack-result");
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        response.Headers.TransferEncodingChunked = true;

        var written = await WriteAsync(response);

        written.ShouldBe(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/x-git-upload-pack-result\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Connection: close\r\n" +
            "\r\n" +
            "e\r\npack-data-here\r\n" +
            "0\r\n\r\n");
    }

    [Fact]
    public async Task a_declared_length_is_preserved_exactly_even_when_the_stream_would_say_otherwise()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.ASCII.GetBytes("abc"))) };
        response.Content.Headers.TryAddWithoutValidation("Content-Length", "7");

        var written = await WriteAsync(response);

        // The declared header passes byte-exact; the body is read exactly, so the short upstream end shows as truncation,
        // never as a completed seven-byte response.
        written.ShouldBe("HTTP/1.1 200 OK\r\nContent-Length: 7\r\nConnection: close\r\n\r\nabc");
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotModified)]
    public async Task a_bodyless_status_carries_no_body_and_no_chunk_terminator(HttpStatusCode status)
    {
        using var response = new HttpResponseMessage(status);

        var written = await WriteAsync(response);

        written.ShouldBe($"HTTP/1.1 {(int)status} {response.ReasonPhrase}\r\nConnection: close\r\n\r\n");
    }

    /// <summary>A HEAD's answer has no body, whatever framing it names: the length it would have had stays in its head.</summary>
    [Theory]
    [InlineData("chunked", "")]
    [InlineData("a length", "Content-Length: 7\r\n")]
    [InlineData("neither", "")]
    public async Task an_answer_to_a_head_request_is_a_head_and_no_body_byte(string framing, string length)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NonSeekStream("ignored"u8.ToArray())) };
        response.Headers.TryAddWithoutValidation("X-Stay", "ok");
        if (framing == "chunked") response.Headers.TransferEncodingChunked = true;
        if (framing == "a length") response.Content.Headers.TryAddWithoutValidation("Content-Length", "7");
        using var target = new MemoryStream();

        (await Writer().WriteAsync(response, Upstream, target, HttpMethod.Head, null, CancellationToken.None)).ShouldBe(EgressEnd.Closed);

        Encoding.ASCII.GetString(target.ToArray()).ShouldBe($"HTTP/1.1 200 OK\r\nX-Stay: ok\r\n{length}Connection: close\r\n\r\n");
    }

    /// <summary>A Location is rewritten only to a host the caller says goes to the workspace's transport, and not at all without one.</summary>
    [Theory]
    [InlineData("https://api.writer.test/x?y=1#z", true, "http://api.writer.test:443/x?y=1#z")]
    [InlineData("https://uploads.writer.test/x", true, "http://uploads.writer.test:443/x")]
    [InlineData("https://elsewhere.test/x", true, "https://elsewhere.test/x")]
    [InlineData("http://api.writer.test/x", true, "http://api.writer.test/x")]
    [InlineData("https://api.writer.test:8443/x", true, "https://api.writer.test:8443/x")]
    [InlineData("https://user@api.writer.test/x", true, "https://user@api.writer.test/x")]
    [InlineData("https://api.writer.test/x?y=1#z", false, "https://api.writer.test/x?y=1#z")]
    [InlineData("/x", false, "/x")]
    public async Task a_location_is_rewritten_for_the_signed_hosts_only_where_the_request_came_through_the_proxy(string location, bool proxied, string written)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent([]) };
        response.Headers.TryAddWithoutValidation("Location", location);
        using var target = new MemoryStream();

        await Writer().WriteAsync(response, new Uri("https://api.writer.test/repos"), target, HttpMethod.Post,
            proxied ? uri => uri.Host is "api.writer.test" or "uploads.writer.test" : null, CancellationToken.None);

        Encoding.ASCII.GetString(target.ToArray()).ShouldContain($"\r\nLocation: {written}\r\n");
    }

    [Fact]
    public async Task a_body_with_neither_length_nor_chunked_framing_is_a_fixed_502()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekStream(Encoding.ASCII.GetBytes("data"))),
        };

        var written = await WriteAsync(response);

        // Close-delimited output is not an option: the sandbox relay would turn the close into a clean end, so the
        // unframed body is refused instead of relayed.
        written.ShouldBe(
            "HTTP/1.1 502 Bad Gateway\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {Encoding.ASCII.GetByteCount("the git provider could not be reached\n")}\r\n" +
            "Connection: close\r\n" +
            "\r\n" +
            "the git provider could not be reached\n");
    }

    [Fact]
    public async Task a_short_read_aborts_before_the_declared_length_completes()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.ASCII.GetBytes("ab"))) };
        response.Content.Headers.TryAddWithoutValidation("Content-Length", "16");

        var written = await WriteAsync(response);

        written.ShouldBe("HTTP/1.1 200 OK\r\nContent-Length: 16\r\nConnection: close\r\n\r\nab");
    }

    [Fact]
    public async Task a_chunked_body_that_ends_early_never_gets_its_terminating_zero()
    {
        var source = new BrokenStream(Encoding.ASCII.GetBytes("partial"), new IOException("the upstream ended"));
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(source) };
        response.Headers.TransferEncodingChunked = true;

        var written = await WriteAsync(response);

        written.ShouldContain("\r\n7\r\npartial\r\n");
        written.ShouldNotContain("0\r\n\r\n");
    }

    [Theory]
    [InlineData("/octo/moved", "http://git.writer.test:443/octo/moved")]
    [InlineData("https://git.writer.test/octo/moved", "http://git.writer.test:443/octo/moved")]
    [InlineData("https://git.writer.test/octo/moved?a=1", "http://git.writer.test:443/octo/moved?a=1")]
    public async Task a_same_provider_location_is_rewritten_to_the_workspace_transport_prefix(string location, string expected)
    {
        using var response = Response(HttpStatusCode.MovedPermanently, "");
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);

        var written = await WriteAsync(response);

        written.ShouldContain($"Location: {expected}\r\n");
    }

    [Theory]
    [InlineData("https://other.host/octo/repo")]
    [InlineData("https://git.writer.test:8443/octo/repo")]
    [InlineData("http://git.writer.test/octo/repo")]
    [InlineData("https://elsewhere.test/")]
    public async Task an_off_provider_location_passes_unchanged(string location)
    {
        using var response = Response(HttpStatusCode.MovedPermanently, "");
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);

        var written = await WriteAsync(response);

        written.ShouldContain($"Location: {location}\r\n");
    }

    [Fact]
    public async Task a_gzip_encoded_body_passes_with_its_coding_and_length_unchanged()
    {
        var packed = Encoding.ASCII.GetBytes("gzip-bytes-here");
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(packed)) };
        response.Content.Headers.TryAddWithoutValidation("Content-Encoding", "gzip");
        response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/x-git-upload-pack-result");
        response.Content.Headers.TryAddWithoutValidation("Content-Length", $"{packed.Length}");

        var written = await WriteAsync(response);

        written.ShouldBe(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Encoding: gzip\r\n" +
            "Content-Type: application/x-git-upload-pack-result\r\n" +
            $"Content-Length: {packed.Length}\r\n" +
            "Connection: close\r\n" +
            "\r\n" +
            "gzip-bytes-here");
    }

    [Fact]
    public async Task a_refusal_response_is_fixed_text_with_a_declared_length_and_connection_close()
    {
        using var target = new MemoryStream();
        await Writer().RefuseAsync(target, "403 Forbidden", GitSmartRequest.NotAllowlisted, CancellationToken.None);

        Encoding.ASCII.GetString(target.ToArray()).ShouldBe(
            "HTTP/1.1 403 Forbidden\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {Encoding.ASCII.GetByteCount(GitSmartRequest.NotAllowlisted + "\n")}\r\n" +
            "Connection: close\r\n" +
            "\r\n" +
            GitSmartRequest.NotAllowlisted + "\n");
    }

    [Fact]
    public async Task the_local_interim_continue_carries_no_connection_close()
    {
        using var target = new MemoryStream();
        await Writer().WriteContinueAsync(target, CancellationToken.None);

        Encoding.ASCII.GetString(target.ToArray()).ShouldBe("HTTP/1.1 100 Continue\r\n\r\n");
    }

    [Fact]
    public async Task a_multi_megabyte_body_crosses_in_streaming_sized_pieces()
    {
        var body = new byte[4 * 1024 * 1024];
        Random.Shared.NextBytes(body);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(body)) };
        response.Content.Headers.TryAddWithoutValidation("Content-Length", $"{body.Length}");

        var bytes = await WriteToBytesAsync(response);
        var split = HeadEnd(bytes);
        split.ShouldBeGreaterThan(0);
        Encoding.ASCII.GetString(bytes.AsSpan(0, split)).ShouldBe(
            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        bytes.AsSpan(split).ToArray().ShouldBe(body);
    }

    /// <summary>The first blank line's end, in bytes: the head is ASCII, the body is not.</summary>
    private static int HeadEnd(byte[] bytes)
    {
        for (var i = 0; i + 3 < bytes.Length; i++)
            if (bytes[i] is (byte)'\r' && bytes[i + 1] is (byte)'\n' && bytes[i + 2] is (byte)'\r' && bytes[i + 3] is (byte)'\n')
                return i + 4;
        return -1;
    }

    /// <summary>A read-only stream that reports no length: what a response without Content-Length looks like to the writer.</summary>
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

    [Fact]
    public async Task a_trickling_peer_cannot_extend_the_drain_past_one_second_total()
    {
        var time = new ManualTime();
        var peer = new ScriptedStream();
        var writer = Writer(time, TimeSpan.FromMinutes(1));

        var draining = writer.DrainAsync(peer, CancellationToken.None);
        await peer.EnteredCount(1); // the first read is waiting
        time.Advance(TimeSpan.FromMilliseconds(500));
        peer.OfferByte();           // the first read gets its byte, inside any per-read limit
        await peer.EnteredCount(2); // the second read is waiting: its per-read timer would not fire for another second
        time.Advance(TimeSpan.FromMilliseconds(500)); // one second of clock since the drain began, in all
        await draining.WaitAsync(TimeSpan.FromSeconds(10)); // the whole-drain deadline ends it, mid-trickle
    }

    /// <summary>Reads complete only when the test offers a byte: every ordering between the drain and the clock is await-driven.</summary>
    private sealed class ScriptedStream : Stream
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource> _entered = [];
        private TaskCompletionSource<int>? _read;
        private int _reads;

        public Task EnteredCount(int n)
        {
            lock (_gate)
            {
                while (_entered.Count < n) _entered.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                return _entered[n - 1].Task;
            }
        }

        public void OfferByte()
        {
            lock (_gate) _read?.TrySetResult(1);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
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
                var wait = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _read = wait;
                if (cancellationToken.CanBeCanceled)
                    cancellationToken.Register(static (state, token) =>
                        ((TaskCompletionSource<int>)state!).TrySetCanceled(token), wait);
                return new ValueTask<int>(wait.Task);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task a_stream_that_stalls_past_the_idle_limit_ends_the_write_as_idle()
    {
        var time = new ManualTime();
        var source = new GatedStream(); // never yields a byte until its token fires; signals when the read begins
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(source) };
        response.Content.Headers.TryAddWithoutValidation("Content-Length", "10");

        using var target = new MemoryStream();
        var writing = Writer(time, TimeSpan.FromSeconds(30)).WriteAsync(response, Upstream, target, CancellationToken.None);
        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); // hang guard only: the read itself is registered
        time.Advance(TimeSpan.FromSeconds(31));
        var ended = await writing.WaitAsync(TimeSpan.FromSeconds(10)); // the clock above is what decides it

        ended.ShouldBe(EgressEnd.Idle);
    }

    /// <summary>Reads that block until the token fires, signalling the first read: with ManualTime the idle timer is the only release.</summary>
    private sealed class GatedStream : Stream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // throws when the token fires; never completes otherwise
            throw new InvalidOperationException();
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Yields its bytes, then throws: the upstream ended early.</summary>
    private sealed class BrokenStream(byte[] prefix, Exception failure) : Stream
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
            if (_at >= prefix.Length) throw failure;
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
}
