using System.Text;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The Git broker's bounded workspace request-head reader (credential-brokered Git, Task 6): one head of at most 16 KiB read under
/// an idle deadline on the supplied time source, malformed lines refused, and every byte read past the blank line preserved in
/// <see cref="GitRequestHead.After"/> so a coalesced head+body write cannot lose the first body bytes. Classification of the head is
/// GitSmartRequest's job: the reader is structural only and even carries a non-1.1 version token through.
/// </summary>
public sealed class GitRequestHeadReaderTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task a_complete_head_is_parsed_into_request_line_and_headers()
    {
        // Given a head with two headers
        var raw = "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1\r\nHost: github.com:443\r\nUser-Agent: git/2.47.0\r\n\r\n"u8.ToArray();

        // When it is read
        var head = await Read(raw);

        // Then the request line's three tokens and every header arrive in order
        head.ShouldNotBeNull();
        head!.Method.ShouldBe("GET");
        head.Target.ShouldBe("http://github.com:443/owner/repo/info/refs?service=git-upload-pack");
        head.Version.ShouldBe("HTTP/1.1");
        head.Headers.Count.ShouldBe(2);
        head.Headers[0].Key.ShouldBe("Host");
        head.Headers[0].Value.ShouldBe("github.com:443");
        head.Headers[1].Key.ShouldBe("User-Agent");
        head.Headers[1].Value.ShouldBe("git/2.47.0");
        head.After.Length.ShouldBe(0);
    }

    [Fact]
    public async Task every_byte_read_past_the_blank_line_is_preserved_in_after()
    {
        // Given a single write coalescing the head, the body, and a pipelined second request
        var body = "0014command=ls-refs"u8.ToArray();
        var pipelined = "GET http://github.com:443/other/repo/info/refs?service=git-upload-pack HTTP/1.1\r\n\r\n"u8.ToArray();
        var raw = new byte[HeadBytes.Length + body.Length + pipelined.Length];
        HeadBytes.CopyTo(raw, 0);
        body.CopyTo(raw, HeadBytes.Length);
        pipelined.CopyTo(raw, HeadBytes.Length + body.Length);

        // When the head is read
        var head = await Read(raw);

        // Then After holds the body and the pipelined request, byte for byte: not one over-read byte is lost
        head.ShouldNotBeNull();
        head!.After.ToArray().ShouldBe(body.Concat(pipelined).ToArray());
    }

    [Fact]
    public async Task a_head_of_exactly_16_kib_is_read()
    {
        // Given a head whose last byte lands exactly on the 16 KiB bound
        var raw = AtLimit(extra: 0);

        // When it is read
        var head = await Read(raw);

        // Then it is accepted
        head.ShouldNotBeNull();
        head!.Method.ShouldBe("GET");
    }

    [Fact]
    public async Task a_head_past_16_kib_is_refused()
    {
        // Given the same head with the filler one byte longer: 16385 bytes before the blank line ends
        var raw = AtLimit(extra: 1);

        // When it is read
        var head = await Read(raw);

        // Then it is refused, not read and not thrown on
        head.ShouldBeNull();
    }

    [Fact]
    public async Task an_idle_head_is_refused_on_the_supplied_time_source()
    {
        // Given a stream that never answers and a manual clock
        var clock = new ManualTime();
        var read = GitRequestHeadReader.ReadAsync(new HungStream(), Idle, clock, CancellationToken.None);
        read.IsCompleted.ShouldBeFalse();

        // When idle time passes with nothing arriving
        clock.Advance(Idle + TimeSpan.FromSeconds(1));

        // Then the read is refused; the long wait is a hang guard, not a verdict boundary
        (await read.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeNull();
    }

    [Fact]
    public async Task the_idle_deadline_resets_as_bytes_arrive()
    {
        // Given a fed stream delivering a head in three chunks
        var chunks = new[]
        {
            "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1\r\nHost: github.com:443\r\n"u8.ToArray(),
            "User-Agent: git/2.47.0\r\n"u8.ToArray(),
            "Accept: */*\r\n\r\n"u8.ToArray(),
        };
        var stream = new FedStream();
        var clock = new ManualTime();
        var read = GitRequestHeadReader.ReadAsync(stream, Idle, clock, CancellationToken.None);

        // When each chunk arrives just inside the idle window, with more than one idle period elapsing in total
        stream.Feed(chunks[0]);
        clock.Advance(Idle - TimeSpan.FromSeconds(1));
        stream.Feed(chunks[1]);
        clock.Advance(Idle - TimeSpan.FromSeconds(1));
        stream.Feed(chunks[2]);

        // Then the head is complete: the deadline is inactivity, not a total budget
        var head = await read.WaitAsync(TimeSpan.FromSeconds(30));
        head.ShouldNotBeNull();
        head!.Headers.Count.ShouldBe(3);
    }

    [Theory]
    [MemberData(nameof(EarlyEnds))]
    public async Task a_head_cut_short_is_refused(byte[] raw, string situation)
    {
        // Given a stream that ends before the blank line: {situation}
        // When it is read
        var head = await Read(raw);

        // Then it is refused rather than parsed from a partial head
        head.ShouldBeNull(situation);
    }

    public static readonly TheoryData<byte[], string> EarlyEnds = new()
    {
        { [], "nothing at all" },
        { "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1"u8.ToArray(), "mid request line" },
        { "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1\r\nHost: github.com:443\r\n"u8.ToArray(), "mid header block" },
        { "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1\r\nHost: github.com:443"u8.ToArray(), "a header line without its CRLF" },
    };

    [Theory]
    [MemberData(nameof(MalformedHeads))]
    public async Task a_malformed_head_is_refused(byte[] raw, string situation)
    {
        // Given a head that is structurally broken: {situation}
        // When it is read
        var head = await Read(raw);

        // Then it is refused
        head.ShouldBeNull(situation);
    }

    public static readonly TheoryData<byte[], string> MalformedHeads = new()
    {
        { Line("GET http://github.com:443/o/r/info/refs?service=git-upload-pack HTTP/1.1\r\nno colon here\r\n"), "a header line without a colon" },
        { Line("GET http://github.com:443/o/r/info/refs?service=git-upload-pack HTTP/1.1\r\n folded: continuation\r\n"), "an obs-fold continuation line" },
        { Line("GET http://github.com:443/o/r/info/refs?service=git-upload-pack HTTP/1.1\r\n: value\r\n"), "an empty header name" },
        { Line("GET http://github.com:443/o/r/info/refs?service=git-upload-pack HTTP/1.1\r\nBad Name: x\r\n"), "a header name with a space" },
        { Line("GET http://github.com:443/o/r/info/refs?service=git-upload-pack HTTP/1.1\r\nX: a\x01b\r\n"), "a control byte in a header line" },
        { "GET http://github.com:443/o/r/info/refs?service=git-upload-pack HTTP/1.1\r\nX: a"u8.ToArray().Concat(new byte[] { 0x80 }).Concat("b\r\n\r\n"u8.ToArray()).ToArray(), "a non-ASCII byte in a header line" },
        { Line("GET  HTTP/1.1\r\n"), "an empty request-line field" },
        { Line("GET http://github.com:443/o/r/info/refs?service=git-upload-pack HTTP/1.1 extra\r\n"), "a four-field request line" },
        { Line("\r\n"), "an empty request line" },
        { Line("GET http://github.com:443/o/r/info/refs?service=git-upload-pack\r\n"), "a version-less request line" },
    };

    [Fact]
    public async Task the_version_token_is_carried_through_even_when_not_1_1()
    {
        // Given a structurally sound HTTP/1.0 head
        var raw = "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.0\r\n\r\n"u8.ToArray();

        // When it is read
        var head = await Read(raw);

        // Then the reader carries the token; the 1.1 rule belongs to classification, not framing
        head.ShouldNotBeNull();
        head!.Version.ShouldBe("HTTP/1.0");
    }

    [Fact]
    public async Task header_values_keep_their_bytes_after_the_first_space()
    {
        // Given a header whose value holds a date and an etag-like token
        var raw = "GET http://github.com:443/o/r/info/refs?service=git-upload-pack HTTP/1.1\r\nIf-Modified-Since: Wed, 11 Nov 2026 12:00:00 GMT\r\nIf-None-Match: \"abc\"\r\n\r\n"u8.ToArray();

        // When it is read
        var head = await Read(raw);

        // Then the values arrive exactly, one leading space consumed
        head.ShouldNotBeNull();
        head!.Headers[0].Value.ShouldBe("Wed, 11 Nov 2026 12:00:00 GMT");
        head.Headers[1].Value.ShouldBe("\"abc\"");
    }

    private static readonly byte[] HeadBytes =
        "POST http://github.com:443/owner/repo/git-upload-pack HTTP/1.1\r\nHost: github.com:443\r\nContent-Length: 20\r\n\r\n"u8.ToArray();

    private static byte[] AtLimit(int extra)
    {
        // A request line plus one header whose value is sized so the blank line's final CRLF lands on byte 16384 + extra.
        var requestLine = "GET http://github.com:443/owner/repo/info/refs?service=git-upload-pack HTTP/1.1\r\n"u8.ToArray();
        const int limit = 16 * 1024;
        var valueLength = limit + extra - requestLine.Length - "X-Filler: ".Length - "\r\n".Length - "\r\n".Length;
        var raw = new byte[limit + extra];
        Array.Copy(requestLine, 0, raw, 0, requestLine.Length);
        var at = requestLine.Length;
        Array.Copy("X-Filler: "u8.ToArray(), 0, raw, at, "X-Filler: ".Length);
        at += "X-Filler: ".Length;
        Array.Fill(raw, (byte)'f', at, valueLength);
        at += valueLength;
        Array.Copy("\r\n\r\n"u8.ToArray(), 0, raw, at, "\r\n\r\n".Length);
        return raw;
    }

    private static byte[] Line(string text) => Encoding.ASCII.GetBytes(text + "\r\n");

    private static Task<GitRequestHead?> Read(byte[] raw) =>
        GitRequestHeadReader.ReadAsync(new MemoryStream(raw), Idle, TimeProvider.System, CancellationToken.None);

    /// <summary>Never answers: reads block until cancelled.</summary>
    private sealed class HungStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    /// <summary>Yields one queued chunk per read and blocks until fed when empty.</summary>
    private sealed class FedStream : Stream
    {
        private readonly Queue<byte[]> _chunks = new();
        private readonly SemaphoreSlim _signal = new(0);
        private byte[] _current = [];
        private int _at;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public void Feed(byte[] chunk)
        {
            lock (_chunks) _chunks.Enqueue(chunk);
            _signal.Release();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_at >= _current.Length)
            {
                await _signal.WaitAsync(cancellationToken);
                lock (_chunks) _current = _chunks.Dequeue();
                _at = 0;
            }

            var n = Math.Min(buffer.Length, _current.Length - _at);
            _current.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
    }
}
