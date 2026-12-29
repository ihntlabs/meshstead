using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Meshstead.Secrets;

/// <summary>
/// Scrubs substituted secret values (literal, URL-encoded, Base64, and decoded Basic-auth Base64 forms) from upstream
/// HTTP response headers and streaming response bodies using <c>O(1)</c> sliding-window memory and smart prefix holdback
/// so non-matching SSE/streaming chunks flush immediately while secrets split across chunk boundaries cannot leak.
/// </summary>
public sealed class SecretResponseScrubber
{
    public const string RedactedText = "[REDACTED]";
    public const int MinPatternLength = 4;
    private static readonly byte[] RedactedBytes = Encoding.UTF8.GetBytes(RedactedText);
    private const int ChunkReadBytes = 64 * 1024;

    private readonly string[] _stringPatterns;
    private readonly byte[][] _bytePatterns;
    private readonly int _maxPatternBytes;

    private SecretResponseScrubber(string[] stringPatterns, byte[][] bytePatterns)
    {
        _stringPatterns = stringPatterns;
        _bytePatterns = bytePatterns;
        _maxPatternBytes = bytePatterns.Length > 0 ? bytePatterns[0].Length : 0;
    }

    public bool HasPatterns => _bytePatterns.Length > 0;

    internal IReadOnlyList<string> Patterns => _stringPatterns;

    public static SecretResponseScrubber? TryCreate(
        IEnumerable<string> substitutedSecretValues,
        IEnumerable<string>? substitutedBasicAuthCredentials = null)
    {
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in substitutedSecretValues)
        {
            if (string.IsNullOrEmpty(v) || v.Length < MinPatternLength)
                continue;
            distinct.Add(v);
            var escaped = Uri.EscapeDataString(v);
            if (!string.Equals(escaped, v, StringComparison.Ordinal))
                distinct.Add(escaped);
            if (v.Length >= 8)
            {
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(v));
                distinct.Add(b64);
            }
        }

        if (substitutedBasicAuthCredentials is not null)
        {
            foreach (var basic in substitutedBasicAuthCredentials)
            {
                if (string.IsNullOrEmpty(basic))
                    continue;
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(basic));
                if (b64.Length >= MinPatternLength)
                    distinct.Add(b64);
            }
        }

        if (distinct.Count == 0)
            return null;

        var pairs = distinct
            .Select(p => (Text: p, Bytes: Encoding.UTF8.GetBytes(p)))
            .Where(p => p.Bytes.Length > 0)
            .OrderByDescending(p => p.Bytes.Length)
            .ThenBy(p => p.Text, StringComparer.Ordinal)
            .ToArray();

        if (pairs.Length == 0)
            return null;

        return new SecretResponseScrubber(
            [.. pairs.Select(p => p.Text)],
            [.. pairs.Select(p => p.Bytes)]);
    }

    /// <summary>
    /// Replaces every matching secret pattern in <paramref name="value"/> left-to-right (longest-first at ties) with
    /// <see cref="RedactedText"/> without re-scanning replacement text.
    /// </summary>
    public string ScrubHeaderValue(string value)
    {
        if (_stringPatterns.Length == 0 || string.IsNullOrEmpty(value))
            return value;

        StringBuilder? sb = null;
        var pos = 0;
        while (pos < value.Length)
        {
            var matchIdx = -1;
            var matchLen = 0;
            foreach (var pat in _stringPatterns)
            {
                var idx = value.IndexOf(pat, pos, StringComparison.Ordinal);
                if (idx < 0) continue;
                if (matchIdx < 0 || idx < matchIdx || (idx == matchIdx && pat.Length > matchLen))
                {
                    matchIdx = idx;
                    matchLen = pat.Length;
                }
            }

            if (matchIdx < 0)
            {
                if (sb is null) return value;
                sb.Append(value, pos, value.Length - pos);
                return sb.ToString();
            }

            sb ??= new StringBuilder(value.Length);
            if (matchIdx > pos)
                sb.Append(value, pos, matchIdx - pos);
            sb.Append(RedactedText);
            pos = matchIdx + matchLen;
        }

        return sb?.ToString() ?? value;
    }

    /// <summary>
    /// Streams <paramref name="source"/> into HTTP/1.1 chunks written to <paramref name="writeChunkAsync"/>, scrubbing all
    /// configured secret byte patterns across arbitrary read/chunk boundaries in <c>O(1)</c> memory. Uses smart prefix
    /// holdback so only the longest suffix matching a strict prefix of a secret pattern is retained between reads.
    /// </summary>
    internal async Task<ScrubStreamOutcome> ScrubToChunksAsync(
        Stream source,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> writeChunkAsync,
        TimeProvider time,
        TimeSpan idle,
        CancellationToken ct)
    {
        if (_bytePatterns.Length == 0)
        {
            var passthrough = new byte[ChunkReadBytes];
            while (true)
            {
                using var idleOut = new CancellationTokenSource(idle, time);
                using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
                int n;
                try
                {
                    n = await source.ReadAsync(passthrough, read.Token);
                }
                catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    return ScrubStreamOutcome.Idle;
                }
                catch (Exception e) when (e is IOException or InvalidDataException)
                {
                    return ScrubStreamOutcome.Aborted;
                }

                if (n == 0) return ScrubStreamOutcome.Completed;
                await writeChunkAsync(passthrough.AsMemory(0, n), ct);
            }
        }

        var maxHoldback = _maxPatternBytes - 1;
        var buffer = new byte[maxHoldback + ChunkReadBytes];
        var buffered = 0;
        using var outBuf = new MemoryStream(ChunkReadBytes);

        while (true)
        {
            using var idleOut = new CancellationTokenSource(idle, time);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
            int n;
            try
            {
                n = await source.ReadAsync(buffer.AsMemory(buffered, buffer.Length - buffered), read.Token);
            }
            catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return ScrubStreamOutcome.Idle;
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                return ScrubStreamOutcome.Aborted;
            }

            if (n == 0)
            {
                if (buffered > 0)
                {
                    outBuf.SetLength(0);
                    ProcessWindow(buffer.AsSpan(0, buffered), isFinal: true, outBuf, out _);
                    if (outBuf.Length > 0)
                        await writeChunkAsync(outBuf.GetBuffer().AsMemory(0, (int)outBuf.Length), ct);
                }
                return ScrubStreamOutcome.Completed;
            }

            buffered += n;
            outBuf.SetLength(0);
            ProcessWindow(buffer.AsSpan(0, buffered), isFinal: false, outBuf, out var consumed);
            if (outBuf.Length > 0)
                await writeChunkAsync(outBuf.GetBuffer().AsMemory(0, (int)outBuf.Length), ct);

            var remaining = buffered - consumed;
            if (remaining > 0 && consumed > 0)
                Buffer.BlockCopy(buffer, consumed, buffer, 0, remaining);
            buffered = remaining;
        }
    }

    private void ProcessWindow(ReadOnlySpan<byte> window, bool isFinal, MemoryStream output, out int consumed)
    {
        var pos = 0;
        var len = window.Length;

        while (pos < len)
        {
            var matchIdx = -1;
            var matchLen = 0;
            var slice = window[pos..];

            foreach (var pat in _bytePatterns)
            {
                var rel = slice.IndexOf(pat);
                if (rel < 0) continue;
                var abs = pos + rel;
                if (matchIdx < 0 || abs < matchIdx || (abs == matchIdx && pat.Length > matchLen))
                {
                    matchIdx = abs;
                    matchLen = pat.Length;
                }
            }

            var safeEnd = isFinal ? len : len - LongestPatternPrefixSuffix(slice);

            if (matchIdx >= 0 && (isFinal || matchIdx < safeEnd))
            {
                if (matchIdx > pos)
                    output.Write(window[pos..matchIdx]);
                output.Write(RedactedBytes);
                pos = matchIdx + matchLen;
                continue;
            }

            if (safeEnd > pos)
                output.Write(window[pos..safeEnd]);
            pos = safeEnd;
            break;
        }

        consumed = pos;
    }

    /// <summary>
    /// Returns the length of the longest suffix of <paramref name="tail"/> that is a strict prefix of at least one
    /// pattern in <see cref="_bytePatterns"/>. Non-matching buffers return <c>0</c>, letting streaming chunks flush at once.
    /// </summary>
    private int LongestPatternPrefixSuffix(ReadOnlySpan<byte> tail)
    {
        if (tail.IsEmpty || _maxPatternBytes <= 1)
            return 0;

        var best = 0;
        var tailLen = tail.Length;
        foreach (var pat in _bytePatterns)
        {
            var maxK = Math.Min(pat.Length - 1, tailLen);
            for (var k = maxK; k > best; k--)
            {
                var start = tailLen - k;
                if (tail[start] != pat[0])
                    continue;
                if (tail.Slice(start, k).SequenceEqual(pat.AsSpan(0, k)))
                {
                    best = k;
                    break;
                }
            }
        }
        return best;
    }

    internal enum ScrubStreamOutcome
    {
        Completed = 0,
        Aborted = 1,
        Idle = 2,
    }

    /// <summary>
    /// Bounded stream wrapper enforcing that a response with a declared <c>Content-Length</c> delivers the exact byte
    /// count before reporting EOF; premature upstream close throws <see cref="EndOfStreamException"/> so chunked framing
    /// never writes a terminating zero chunk on a truncated upstream body.
    /// </summary>
    internal sealed class ExactLengthStream(Stream inner, long expectedBytes) : Stream
    {
        private long _remaining = expectedBytes;

        public long Remaining => _remaining;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var toRead = (int)Math.Min(count, _remaining);
            var n = inner.Read(buffer, offset, toRead);
            if (n == 0) throw new EndOfStreamException("Upstream ended before declared Content-Length.");
            _remaining -= n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) return 0;
            var toRead = (int)Math.Min(buffer.Length, _remaining);
            var n = await inner.ReadAsync(buffer[..toRead], cancellationToken);
            if (n == 0) throw new EndOfStreamException("Upstream ended before declared Content-Length.");
            _remaining -= n;
            return n;
        }
    }

    /// <summary>Replays already-peeked header bytes before streaming the rest of <paramref name="inner"/>.</summary>
    internal sealed class PrefixedStream(byte[] prefix, int count, Stream inner) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count1)
        {
            if (_pos < count)
            {
                var n = Math.Min(count1, count - _pos);
                Buffer.BlockCopy(prefix, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            return inner.Read(buffer, offset, count1);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos < count)
            {
                var n = Math.Min(buffer.Length, count - _pos);
                prefix.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return ValueTask.FromResult(n);
            }
            return inner.ReadAsync(buffer, cancellationToken);
        }
    }

    /// <summary>
    /// Strict Brotli decompression stream backed by <see cref="BrotliDecoder"/> that throws
    /// <see cref="InvalidDataException"/> if the underlying stream reaches EOF before <see cref="OperationStatus.Done"/>.
    /// </summary>
    internal sealed class StrictBrotliStream(Stream inner) : Stream
    {
        private BrotliDecoder _decoder = new();
        private readonly byte[] _inBuf = new byte[16 * 1024];
        private int _inPos;
        private int _inLen;
        private bool _finished;
        private bool _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (_finished || destination.IsEmpty)
                return 0;

            while (true)
            {
                var status = _decoder.Decompress(
                    _inBuf.AsSpan(_inPos, _inLen - _inPos),
                    destination.Span,
                    out var consumed,
                    out var written);
                _inPos += consumed;

                if (status == OperationStatus.Done)
                {
                    _finished = true;
                    return written;
                }
                if (status == OperationStatus.InvalidData)
                    throw new InvalidDataException("Corrupt Brotli response stream.");
                if (written > 0)
                    return written;

                // NeedMoreData with 0 written: compact remaining input and read more from upstream.
                var leftover = _inLen - _inPos;
                if (leftover > 0 && _inPos > 0)
                    Buffer.BlockCopy(_inBuf, _inPos, _inBuf, 0, leftover);
                _inPos = 0;
                _inLen = leftover;

                var read = await inner.ReadAsync(_inBuf.AsMemory(_inLen, _inBuf.Length - _inLen), cancellationToken);
                if (read == 0)
                    throw new InvalidDataException("Truncated Brotli response stream.");
                _inLen += read;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                _decoder.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Captures total raw bytes and the last <paramref name="tailSize"/> raw bytes read from <paramref name="inner"/>.</summary>
    internal sealed class TailTapStream(Stream inner, int tailSize) : Stream
    {
        private readonly byte[] _ring = new byte[tailSize];
        private int _ringCount;

        public long TotalBytes { get; private set; }

        public void CopyTailTo(Span<byte> dest) => _ring.AsSpan(0, _ringCount).CopyTo(dest);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            if (n > 0) Record(buffer.AsSpan(offset, n));
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            if (n > 0) Record(buffer.Span[..n]);
            return n;
        }

        private void Record(ReadOnlySpan<byte> chunk)
        {
            TotalBytes += chunk.Length;
            if (chunk.Length >= tailSize)
            {
                chunk[^tailSize..].CopyTo(_ring);
                _ringCount = tailSize;
                return;
            }
            var keep = Math.Min(_ringCount, tailSize - chunk.Length);
            if (keep > 0)
                Buffer.BlockCopy(_ring, _ringCount - keep, _ring, 0, keep);
            chunk.CopyTo(_ring.AsSpan(keep));
            _ringCount = keep + chunk.Length;
        }
    }

    /// <summary>
    /// Strict GZip decompression stream that verifies the 8-byte RFC 1952 trailer (CRC-32 + ISIZE) on EOF so truncated
    /// gzip responses throw <see cref="InvalidDataException"/> instead of silently completing.
    /// </summary>
    internal sealed class StrictGZipStream : Stream
    {
        private static readonly uint[] CrcTable = BuildCrcTable();
        private readonly TailTapStream _tap;
        private readonly GZipStream _gzip;
        private uint _crc = 0xFFFF_FFFFu;
        private uint _isize;
        private bool _verified;

        public StrictGZipStream(Stream inner)
        {
            _tap = new TailTapStream(inner, 8);
            _gzip = new GZipStream(_tap, CompressionMode.Decompress, leaveOpen: true);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _gzip.Read(buffer, offset, count);
            if (n > 0)
            {
                UpdateCrc(buffer.AsSpan(offset, n));
                return n;
            }
            VerifyTrailer();
            return 0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await _gzip.ReadAsync(buffer, cancellationToken);
            if (n > 0)
            {
                UpdateCrc(buffer.Span[..n]);
                return n;
            }
            VerifyTrailer();
            return 0;
        }

        private void UpdateCrc(ReadOnlySpan<byte> data)
        {
            var crc = _crc;
            foreach (var b in data)
                crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            _crc = crc;
            unchecked { _isize += (uint)data.Length; }
        }

        private void VerifyTrailer()
        {
            if (_verified) return;
            _verified = true;
            if (_tap.TotalBytes < 18)
                throw new InvalidDataException("Truncated GZip response stream.");
            Span<byte> tail = stackalloc byte[8];
            _tap.CopyTailTo(tail);
            var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(tail[..4]);
            var expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(tail[4..]);
            var actualCrc = _crc ^ 0xFFFF_FFFFu;
            if (actualCrc != expectedCrc || _isize != expectedSize)
                throw new InvalidDataException("Truncated or corrupt GZip trailer.");
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = i;
                for (var j = 0; j < 8; j++)
                    c = (c & 1) != 0 ? 0xEDB8_8320u ^ (c >> 1) : c >> 1;
                table[i] = c;
            }
            return table;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _gzip.Dispose();
                _tap.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Strict ZLib (RFC 1950 HTTP <c>deflate</c>) decompression stream that verifies the 4-byte big-endian Adler-32
    /// trailer on EOF so truncated zlib responses throw <see cref="InvalidDataException"/> instead of silently completing.
    /// </summary>
    internal sealed class StrictZLibStream : Stream
    {
        private readonly TailTapStream _tap;
        private readonly ZLibStream _zlib;
        private uint _s1 = 1;
        private uint _s2;
        private bool _verified;

        public StrictZLibStream(Stream inner)
        {
            _tap = new TailTapStream(inner, 4);
            _zlib = new ZLibStream(_tap, CompressionMode.Decompress, leaveOpen: true);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _zlib.Read(buffer, offset, count);
            if (n > 0)
            {
                UpdateAdler32(buffer.AsSpan(offset, n));
                return n;
            }
            VerifyTrailer();
            return 0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await _zlib.ReadAsync(buffer, cancellationToken);
            if (n > 0)
            {
                UpdateAdler32(buffer.Span[..n]);
                return n;
            }
            VerifyTrailer();
            return 0;
        }

        private void UpdateAdler32(ReadOnlySpan<byte> data)
        {
            var s1 = _s1;
            var s2 = _s2;
            foreach (var b in data)
            {
                s1 = (s1 + b) % 65521u;
                s2 = (s2 + s1) % 65521u;
            }
            _s1 = s1;
            _s2 = s2;
        }

        private void VerifyTrailer()
        {
            if (_verified) return;
            _verified = true;
            if (_tap.TotalBytes < 6)
                throw new InvalidDataException("Truncated ZLib response stream.");
            Span<byte> tail = stackalloc byte[4];
            _tap.CopyTailTo(tail);
            var expectedAdler = BinaryPrimitives.ReadUInt32BigEndian(tail);
            var actualAdler = (_s2 << 16) | _s1;
            if (actualAdler != expectedAdler)
                throw new InvalidDataException("Truncated or corrupt ZLib trailer.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _zlib.Dispose();
                _tap.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
