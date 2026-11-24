using System.Text;

namespace Meshstead.Tools.Git;

/// <summary>
/// The core's bounded reader for one workspace request head on the Git broker path (the sandbox's own 16 KiB/10-second bound ran
/// before the core ever saw the socket; this is the core's matching bound on the bytes the sandbox hands over). The head may take at
/// most <see cref="MaxHeadBytes"/> including its blank line and at most <see cref="ReadAsync"/>'s idle time between bytes, on the
/// supplied time source; a head that overruns either, ends early, or is structurally malformed is refused with null. Bytes read past
/// the blank line are preserved in <see cref="GitRequestHead.After"/>: they belong to the body or to a pipelined request, and the
/// reader never decides which - it only makes sure they are not lost.
/// </summary>
public static class GitRequestHeadReader
{
    /// <summary>The longest head read, its blank line included; a longer one is refused.</summary>
    public const int MaxHeadBytes = 16 * 1024;

    private static readonly byte[] End = "\r\n\r\n"u8.ToArray();

    /// <summary>
    /// Reads one head from <paramref name="source"/>, or null when the head outruns <see cref="MaxHeadBytes"/> or the idle time,
    /// the stream ends early, or the head is malformed. The idle deadline is inactivity between bytes, not a total budget, and runs
    /// on <paramref name="time"/>.
    /// </summary>
    public static async Task<GitRequestHead?> ReadAsync(Stream source, TimeSpan idle, TimeProvider time, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(time);

        // One byte past the limit, so a head that ends exactly at it is read and one that does not is known to be too long.
        var buffer = new byte[MaxHeadBytes + 1];
        var filled = 0;
        while (filled < buffer.Length)
        {
            using var idleOut = new CancellationTokenSource(idle, time);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
            int n;
            try
            {
                n = await source.ReadAsync(buffer.AsMemory(filled), read.Token);
            }
            catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return null;
            }

            if (n == 0) return null;
            // The blank line may straddle two reads: look from three bytes before this one.
            var from = Math.Max(0, filled - (End.Length - 1));
            filled += n;
            var at = buffer.AsSpan(from, filled - from).IndexOf(End);
            if (at < 0) continue;
            var headLength = from + at + End.Length;
            if (headLength > MaxHeadBytes) return null;
            // Copies, so the 16 KiB buffer is not held for the exchange's life.
            return Parse(buffer.AsMemory(0, headLength).ToArray(), buffer.AsMemory(headLength, filled - headLength).ToArray());
        }

        return null;
    }

    /// <summary>
    /// The head in <paramref name="head"/>, or null when a line is not printable ASCII, the request line is not exactly three
    /// non-empty fields, or a header line has no token name before its colon. Values lose exactly one leading space.
    /// </summary>
    private static GitRequestHead? Parse(byte[] head, byte[] after)
    {
        var rest = head.AsSpan()[..^End.Length];
        var lines = new List<string>();
        while (true)
        {
            var end = rest.IndexOf("\r\n"u8);
            var line = end < 0 ? rest : rest[..end];
            if (line.IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E) >= 0) return null;
            lines.Add(Encoding.ASCII.GetString(line));
            if (end < 0) break;
            rest = rest[(end + 2)..];
        }

        if (lines.Count == 0) return null;
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request.Any(string.IsNullOrEmpty)) return null;

        var headers = new List<KeyValuePair<string, string>>(lines.Count - 1);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) return null;
            var name = line[..colon];
            if (!name.All(IsTokenChar)) return null;
            var value = line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            headers.Add(new KeyValuePair<string, string>(name, value));
        }

        return new GitRequestHead(request[0], request[1], request[2], headers, after);
    }

    private static bool IsTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
}
