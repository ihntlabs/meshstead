using System.Net;

namespace Meshstead.Tools.Git;

/// <summary>
/// The body of an admitted service POST as the upstream HTTP stack sends it. The reader's over-read prefix is consumed before the
/// body source, so a coalesced head+body write loses nothing. A Content-Length body (<see cref="ForLength"/>) is a
/// bounded stream: exactly the declared bytes cross, the source is never read past them - a pipelined second request stays unread -
/// and an early end throws rather than shipping a truncated body. A chunked body (<see cref="ForChunked"/>) is decoded from its
/// framing, with only a bare <c>0\r\n\r\n</c> accepted as the end, and reports its length as unknown so the stack re-chunks it
/// upstream instead of close-delimiting. Bytes after the declared body are never interpreted as another request.
/// </summary>
public sealed class GitRequestContent : HttpContent
{
    internal const string EarlyEndMessage = "the git request body ended before its declared end";
    internal const string BadFramingMessage = "the git request body has invalid chunk framing";

    // Chunk sizes Git sends are small; a line past this is framing, not a number.
    private const int MaxChunkLine = 16;
    private const int BufferSize = 32 * 1024;

    private readonly ReadOnlyMemory<byte> _prefix;
    private readonly Stream _source;
    private readonly long? _length;

    private GitRequestContent(ReadOnlyMemory<byte> prefix, Stream source, long? length)
    {
        _prefix = prefix;
        _source = source;
        _length = length;
    }

    /// <summary>A body of exactly <paramref name="length"/> bytes: the prefix first, then the source, never one byte more.</summary>
    public static GitRequestContent ForLength(ReadOnlyMemory<byte> prefix, Stream source, long length)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        return new GitRequestContent(prefix, source, length);
    }

    /// <summary>A body in chunked framing, decoded as it streams; the stack re-chunks it upstream.</summary>
    public static GitRequestContent ForChunked(ReadOnlyMemory<byte> prefix, Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new GitRequestContent(prefix, source, null);
    }

    protected override bool TryComputeLength(out long length)
    {
        // Unknown for chunked: the stack must re-chunk, never close-delimit.
        if (_length is { } declared)
        {
            length = declared;
            return true;
        }

        length = 0;
        return false;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (_length.HasValue) await CopyDeclaredAsync(stream, cancellationToken);
        else await DecodeChunkedAsync(stream, cancellationToken);
    }

    private async Task CopyDeclaredAsync(Stream output, CancellationToken ct)
    {
        var remaining = _length!.Value;
        var fromPrefix = (int)Math.Min(remaining, _prefix.Length);
        if (fromPrefix > 0)
        {
            await output.WriteAsync(_prefix[..fromPrefix], ct);
            remaining -= fromPrefix;
        }

        var buffer = new byte[BufferSize];
        while (remaining > 0)
        {
            var want = (int)Math.Min(remaining, buffer.Length);
            var read = await _source.ReadAsync(buffer.AsMemory(0, want), ct);
            if (read == 0) throw new EndOfStreamException(EarlyEndMessage);
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    private async Task DecodeChunkedAsync(Stream output, CancellationToken ct)
    {
        var input = new ChainReader(_prefix, _source);
        while (true)
        {
            var sizeLine = await input.ReadLineAsync(MaxChunkLine, ct);
            if (!TryParseChunkSize(sizeLine, out var size)) throw new IOException(BadFramingMessage);
            if (size == 0)
            {
                // Only a bare zero chunk ends the body: trailers or an extension are not the documented row.
                if ((await input.ReadLineAsync(MaxChunkLine, ct)).Length != 0) throw new IOException(BadFramingMessage);
                return;
            }

            await input.CopyToAsync(output, size, ct);
            if ((await input.ReadLineAsync(0, ct)).Length != 0) throw new IOException(BadFramingMessage);
        }
    }

    private static bool TryParseChunkSize(string line, out long size)
    {
        size = 0;
        if (line.Length == 0) return false;
        foreach (var c in line)
        {
            int digit;
            switch (c)
            {
                case >= '0' and <= '9': digit = c - '0'; break;
                case >= 'a' and <= 'f': digit = c - 'a' + 10; break;
                case >= 'A' and <= 'F': digit = c - 'A' + 10; break;
                default: return false;
            }

            // Range-check before the arithmetic: a 16-digit size can pass long's range, wrap negative, and
            // be copied as "no bytes", leaving malformed framing to read as a clean empty body.
            if (size > (long.MaxValue - digit) / 16) return false;
            size = size * 16 + digit;
        }

        return true;
    }

    /// <summary>
    /// The body source with the over-read prefix in front of it. Framing bytes are read one at a time and chunk data exactly, so
    /// the source is never read past the body's end: a pipelined byte stays in the source, unread.
    /// </summary>
    private sealed class ChainReader
    {
        private readonly ReadOnlyMemory<byte> _prefix;
        private readonly Stream _source;
        private readonly byte[] _buffer = new byte[BufferSize];
        private readonly byte[] _one = new byte[1];
        private int _prefixAt;

        public ChainReader(ReadOnlyMemory<byte> prefix, Stream source)
        {
            _prefix = prefix;
            _source = source;
        }

        public async Task<string> ReadLineAsync(int max, CancellationToken ct)
        {
            var line = new List<byte>();
            while (true)
            {
                var b = await ReadByteAsync(ct);
                if (b < 0) throw new EndOfStreamException(EarlyEndMessage);
                if (b == '\r')
                {
                    var next = await ReadByteAsync(ct);
                    if (next < 0) throw new EndOfStreamException(EarlyEndMessage);
                    if (next == '\n') return System.Text.Encoding.ASCII.GetString(line.ToArray());
                    line.Add((byte)'\r');
                    line.Add((byte)next);
                }
                else
                {
                    line.Add((byte)b);
                }

                if (line.Count > max) throw new IOException(BadFramingMessage);
            }
        }

        public async Task CopyToAsync(Stream output, long count, CancellationToken ct)
        {
            var remaining = count;
            while (remaining > 0)
            {
                ReadOnlyMemory<byte> chunk;
                if (_prefixAt < _prefix.Length)
                {
                    var take = (int)Math.Min(remaining, _prefix.Length - _prefixAt);
                    chunk = _prefix.Slice(_prefixAt, take);
                    _prefixAt += take;
                }
                else
                {
                    // At most the remaining body: never one byte more pulled off the source.
                    var want = (int)Math.Min(remaining, _buffer.Length);
                    var read = await _source.ReadAsync(_buffer.AsMemory(0, want), ct);
                    if (read == 0) throw new EndOfStreamException(EarlyEndMessage);
                    chunk = _buffer.AsMemory(0, read);
                }

                await output.WriteAsync(chunk, ct);
                remaining -= chunk.Length;
            }
        }

        private async ValueTask<int> ReadByteAsync(CancellationToken ct)
        {
            if (_prefixAt < _prefix.Length) return _prefix.Span[_prefixAt++];
            var read = await _source.ReadAsync(_one, ct);
            return read == 0 ? -1 : _one[0];
        }
    }
}
