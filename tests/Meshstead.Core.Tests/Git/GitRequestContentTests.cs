using System.Text;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The Git broker's request-body content (credential-brokered Git, Task 6): <see cref="GitRequestContent"/> consumes the reader's
/// over-read prefix before the body source, so a coalesced head+body write loses nothing; a Content-Length body is a bounded stream
/// that reads exactly the declared bytes and throws on an early end; a chunked body is decoded from its framing and re-chunked by
/// the upstream HTTP stack. Trailing bytes - a pipelined second request - are never consumed and never become another request.
/// </summary>
public sealed class GitRequestContentTests
{
    private const string EarlyEnd = "the git request body ended before its declared end";
    private const string BadFraming = "the git request body has invalid chunk framing";

    [Fact]
    public async Task the_prefix_is_consumed_before_the_source_in_order()
    {
        // Given a length body whose first bytes the head reader over-read into After
        var prefix = "hel"u8.ToArray();
        var source = new MemoryStream("lo world, again"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForLength(prefix, source, 11);
        var bytes = await content.ReadAsByteArrayAsync();

        // Then every body byte arrives in order
        Encoding.ASCII.GetString(bytes).ShouldBe("hello world");
    }

    [Fact]
    public async Task a_coalesced_head_body_write_loses_nothing_and_the_pipelined_rest_stays_unread()
    {
        // Given the bytes of a length-framed POST - head, body, and a pipelined second request in one buffer - arriving
        // five bytes at a time, so the head reader over-reads part of the body
        var head = "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1\r\nHost: github.com:443\r\nContent-Type: application/x-git-upload-pack-request\r\nContent-Length: 20\r\n\r\n"u8.ToArray();
        var body = "0014command=ls-refs"u8.ToArray();
        var pipelined = "GET http://github.com:443/other/repo/info/refs?service=git-upload-pack HTTP/1.1\r\n\r\n"u8.ToArray();
        var raw = head.Concat(body).Concat(pipelined).ToArray();
        var source = new CappedStream(raw, 5);

        // When the reader takes the head and the content takes the body
        var read = await GitRequestHeadReader.ReadAsync(source, TimeSpan.FromSeconds(10), TimeProvider.System, CancellationToken.None);
        read.ShouldNotBeNull();
        read!.After.Length.ShouldBeGreaterThan(0);
        var content = GitRequestContent.ForLength(read.After, source, body.Length);
        var bytes = await content.ReadAsByteArrayAsync();

        // Then the body is whole, prefix and source seamless
        bytes.ShouldBe(body);

        // And the pipelined second request is still in the source, untouched: never consumed, never another request
        var rest = new byte[pipelined.Length];
        var got = 0;
        while (got < rest.Length) got += await source.ReadAsync(rest.AsMemory(got));
        rest.ShouldBe(pipelined);
    }

    [Fact]
    public async Task a_length_body_never_reads_past_the_declared_bytes()
    {
        // Given a source holding more than the declared body
        var source = new MemoryStream("body!GET /second HTTP/1.1"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForLength(Array.Empty<byte>(), source, 5);
        var bytes = await content.ReadAsByteArrayAsync();

        // Then only the declared bytes cross, and the rest is still there
        Encoding.ASCII.GetString(bytes).ShouldBe("body!");
        Encoding.ASCII.GetString(source.ToArray()[(int)source.Position..]).ShouldBe("GET /second HTTP/1.1");
    }

    [Fact]
    public async Task a_length_body_throws_on_an_early_end()
    {
        // Given a source that ends before the declared length
        var source = new MemoryStream("abc"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForLength(Array.Empty<byte>(), source, 10);

        // Then the declared end is enforced, not silently shortened (the HttpContent API wraps the refusal)
        var ex = await Should.ThrowAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()));
        ex.InnerException.ShouldBeOfType<EndOfStreamException>();
        ex.InnerException!.Message.ShouldBe(EarlyEnd);
    }

    [Fact]
    public async Task a_length_body_throws_even_when_the_prefix_covers_part_of_the_gap()
    {
        // Given a two-byte prefix and a source two bytes short
        var content = GitRequestContent.ForLength("ab"u8.ToArray(), new MemoryStream("cd"u8.ToArray()), 6);

        // When the content streams
        var ex = await Should.ThrowAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()));

        // Then it refuses rather than shipping a truncated pack
        ex.InnerException.ShouldBeOfType<EndOfStreamException>();
        ex.InnerException!.Message.ShouldBe(EarlyEnd);
    }

    [Fact]
    public async Task a_zero_length_body_reads_nothing_at_all()
    {
        // Given a zero length and a live source
        var source = new MemoryStream("untouched"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForLength(Array.Empty<byte>(), source, 0);
        var bytes = await content.ReadAsByteArrayAsync();

        // Then it is empty and the source is unread
        bytes.ShouldBeEmpty();
        source.Position.ShouldBe(0);
    }

    [Fact]
    public async Task a_prefix_longer_than_the_declared_body_is_not_fully_consumed()
    {
        // Given an over-read that already holds the body and the start of a pipelined request
        var prefix = "body!GET /second HTTP/1.1"u8.ToArray();
        var source = new MemoryStream("never read"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForLength(prefix, source, 5);
        var bytes = await content.ReadAsByteArrayAsync();

        // Then the body is the prefix's first bytes only and the source is never touched
        Encoding.ASCII.GetString(bytes).ShouldBe("body!");
        source.Position.ShouldBe(0);
    }

    [Fact]
    public async Task a_chunked_body_is_decoded_to_its_bytes()
    {
        // Given a chunked body of several chunks
        var source = new MemoryStream("4\r\nWiki\r\n5\r\npedia\r\n0\r\n\r\n"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), source);
        var bytes = await content.ReadAsByteArrayAsync();

        // Then the framing is gone and the bytes are whole
        Encoding.ASCII.GetString(bytes).ShouldBe("Wikipedia");
    }

    [Fact]
    public async Task a_chunked_body_split_between_prefix_and_source_is_decoded()
    {
        // Given a coalesced write whose chunk boundary straddles the over-read
        var prefix = "4\r\nWi"u8.ToArray();
        var source = new MemoryStream("ki\r\n5\r\npedia\r\n0\r\n\r\n"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForChunked(prefix, source);
        var bytes = await content.ReadAsByteArrayAsync();

        // Then nothing of the body is lost at the seam
        Encoding.ASCII.GetString(bytes).ShouldBe("Wikipedia");
    }

    [Fact]
    public async Task a_chunked_body_leaves_the_pipelined_rest_unread()
    {
        // Given a chunked body followed by a pipelined second request
        var source = new MemoryStream("3\r\nabc\r\n0\r\n\r\nGET /second HTTP/1.1"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), source);
        var bytes = await content.ReadAsByteArrayAsync();

        // Then the body is decoded and everything after the terminating zero chunk stays in the source
        Encoding.ASCII.GetString(bytes).ShouldBe("abc");
        Encoding.ASCII.GetString(source.ToArray()[(int)source.Position..]).ShouldBe("GET /second HTTP/1.1");
    }

    [Fact]
    public async Task a_chunked_body_throws_on_an_early_end()
    {
        // Given a chunked body that stops mid-chunk
        var source = new MemoryStream("4\r\nWi"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), source);

        // Then the early end is refused, not re-framed as complete
        var ex = await Should.ThrowAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()));
        ex.InnerException.ShouldBeOfType<EndOfStreamException>();
        ex.InnerException!.Message.ShouldBe(EarlyEnd);
    }

    [Fact]
    public async Task a_chunked_body_throws_when_the_zero_chunk_never_arrives()
    {
        // Given a chunked body whose stream ends after the data but before the terminator
        var source = new MemoryStream("4\r\nWiki\r\n"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), source);

        // Then it refuses rather than claiming a complete body
        var ex = await Should.ThrowAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()));
        ex.InnerException.ShouldBeOfType<EndOfStreamException>();
        ex.InnerException!.Message.ShouldBe(EarlyEnd);
    }

    [Theory]
    [MemberData(nameof(BadChunkedBodies))]
    public async Task malformed_chunk_framing_is_refused(byte[] raw, string situation)
    {
        // Given a chunked body whose framing is broken: {situation}
        // When the content streams
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), new MemoryStream(raw));

        // Then the framing error is refused with the fixed sentence
        var ex = await Should.ThrowAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()), situation);
        ex.InnerException.ShouldBeOfType<IOException>();
        ex.InnerException!.Message.ShouldBe(BadFraming);
    }

    public static readonly TheoryData<byte[], string> BadChunkedBodies = new()
    {
        { "zz\r\nWiki\r\n0\r\n\r\n"u8.ToArray(), "a non-hex chunk size" },
        { "4\r\nWikiXX5\r\npedia\r\n0\r\n\r\n"u8.ToArray(), "no CRLF after the chunk data" },
        { "4;ext=1\r\nWiki\r\n0\r\n\r\n"u8.ToArray(), "a chunk extension" },
        { "4\r\nWiki\r\n0\r\nX-Trailer: y\r\n\r\n"u8.ToArray(), "trailers after the zero chunk" },
        { "00000000000000000000000004\r\nWiki\r\n0\r\n\r\n"u8.ToArray(), "an absurd chunk size line" },
        { "ffffffffffffffff\r\n\r\n0\r\n\r\n"u8.ToArray(), "a chunk size past long's range" },
        { "8000000000000000\r\n\r\n0\r\n\r\n"u8.ToArray(), "the smallest chunk size past long's range" },
    };

    [Fact]
    public async Task a_maximal_chunk_size_is_an_impractical_body_not_a_clean_one()
    {
        // Given a chunk size of exactly long.MaxValue framing an empty stream: valid digits, impossible body
        var source = new MemoryStream("7fffffffffffffff\r\n"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), source);

        // Then it refuses on the early end; it never reports the malformed framing as a complete body
        var ex = await Should.ThrowAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()));
        ex.InnerException.ShouldBeOfType<EndOfStreamException>();
        ex.InnerException!.Message.ShouldBe(EarlyEnd);
    }

    [Fact]
    public async Task a_chunk_cut_short_of_its_size_is_an_early_end_not_bad_framing()
    {
        // Given a chunk that declares four bytes and delivers three before the stream ends
        var source = new MemoryStream("4\r\nWik"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), source);

        // Then it is the early-end refusal: the framing was fine, the body was not whole
        var ex = await Should.ThrowAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()));
        ex.InnerException.ShouldBeOfType<EndOfStreamException>();
        ex.InnerException!.Message.ShouldBe(EarlyEnd);
    }

    [Fact]
    public async Task a_chunk_extension_after_the_zero_size_line_is_refused()
    {
        // Given a zero chunk carrying an extension
        var source = new MemoryStream("1\r\na\r\n0;done=1\r\n\r\n"u8.ToArray());

        // When the content streams
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), source);

        // Then the terminator is not the bare zero chunk the row requires
        var ex = await Should.ThrowAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()));
        ex.InnerException.ShouldBeOfType<IOException>();
        ex.InnerException!.Message.ShouldBe(BadFraming);
    }

    [Fact]
    public async Task a_chunked_body_reports_its_length_as_unknown_for_rechunking()
    {
        // Given any chunked body
        var content = GitRequestContent.ForChunked(Array.Empty<byte>(), new MemoryStream("0\r\n\r\n"u8.ToArray()));

        // When the stack asks for the length
        var known = content.Headers.ContentLength;

        // Then the answer is unknown, so the upstream stack re-chunks rather than close-delimiting
        known.ShouldBeNull();
    }

    /// <summary>A read stream that never returns more than <see cref="_cap"/> bytes per read, however much is asked.</summary>
    private sealed class CappedStream(byte[] bytes, int cap) : MemoryStream(bytes)
    {
        private readonly int _cap = cap;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, _cap)], cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, _cap), cancellationToken);
    }
}
