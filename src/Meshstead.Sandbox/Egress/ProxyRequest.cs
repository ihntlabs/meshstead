using System.Text;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// One proxy request head from a workspace's forwarder: <c>CONNECT host:port HTTP/1.x</c> (a tunnel), or an absolute-form plain-http
/// request (<c>GET http://host[:port]/... HTTP/1.x</c>), which the service only frames for the core to decide on, or a path with its one
/// <c>Host</c> (<c>GET /... HTTP/1.1</c>, what a client sends down the egress socket itself), which is framed as plain HTTP for that host on
/// 443. Only the request line is read, and for a path the header lines' names and the <c>Host</c>; the rest is passed over unread. <see cref="Head"/> is the head's bytes, its blank line included, and <see cref="After"/> the bytes
/// the workspace had already sent behind it, which are not read at all: they belong to the tunnel.
/// </summary>
internal sealed record ProxyRequest(EgressKind Kind, string Host, int Port, ReadOnlyMemory<byte> Head, ReadOnlyMemory<byte> After)
{
    /// <summary>The longest head read, its blank line included; a longer one is refused.</summary>
    public const int MaxHeadBytes = 16 * 1024;
    /// <summary>The longest a head may take to arrive.</summary>
    public static readonly TimeSpan HeadTime = TimeSpan.FromSeconds(10);

    private static readonly byte[] End = "\r\n\r\n"u8.ToArray();

    /// <summary>
    /// Reads one head from <paramref name="client"/>: the request, or null when it is longer than <see cref="MaxHeadBytes"/>, slower than
    /// <see cref="HeadTime"/>, cut short, or not one this service frames (<see cref="Parse"/>).
    /// </summary>
    public static async Task<ProxyRequest?> ReadAsync(Stream client, TimeProvider time, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(HeadTime, time);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
        // One byte past the limit, so a head that ends exactly at it is read and one that does not is known to be too long.
        var buffer = new byte[MaxHeadBytes + 1];
        var filled = 0;
        try
        {
            while (filled < buffer.Length)
            {
                var n = await client.ReadAsync(buffer.AsMemory(filled), read.Token);
                if (n == 0) return null;
                // The end may straddle two reads: look from three bytes before this one.
                var from = Math.Max(0, filled - (End.Length - 1));
                filled += n;
                var at = buffer.AsSpan(from, filled - from).IndexOf(End);
                if (at < 0) continue;
                var headLength = from + at + End.Length;
                if (headLength > MaxHeadBytes) return null;
                // Copies, so the 16 KiB buffer is not held for the tunnel's life.
                return Parse(buffer.AsMemory(0, headLength).ToArray(), buffer.AsMemory(headLength, filled - headLength).ToArray());
            }
            return null;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// The request in <paramref name="head"/> (a whole head, ending in its blank line), or null. The request line is exactly three fields with
    /// one space between them, of printable ASCII, and the version <c>HTTP/1.1</c> or <c>HTTP/1.0</c>:
    /// <list type="bullet">
    /// <item><c>CONNECT host:port</c>, the port in digits from 1 to 65535 with no leading zero;</item>
    /// <item>any other method, all capitals, with an <c>http://</c> target; its port as above, or 80;</item>
    /// <item>any other method, all capitals, with a path (one leading slash) over <c>HTTP/1.1</c>, and exactly one <c>Host</c> header, a name
    /// with no port or <c>:443</c>: that host, on 443.</item>
    /// </list>
    /// The host is a name of letters, digits, <c>.</c>, <c>-</c> and <c>_</c>, or an IPv6 literal in brackets, at most
    /// <see cref="EgressWire.MaxHostLength"/>: so no userinfo (<c>@</c>), no space, no percent sign and no path ever reaches the core.
    /// </summary>
    internal static ProxyRequest? Parse(ReadOnlyMemory<byte> head, ReadOnlyMemory<byte> after)
    {
        var span = head.Span;
        var lineEnd = span.IndexOf("\r\n"u8);
        if (lineEnd < 0) return null;
        foreach (var b in span[..lineEnd])
            if (b is < 0x20 or > 0x7E) return null;
        var parts = Encoding.ASCII.GetString(span[..lineEnd]).Split(' ');
        if (parts.Length != 3 || parts[2] is not ("HTTP/1.1" or "HTTP/1.0")) return null;
        var (method, target) = (parts[0], parts[1]);
        if (method.Length == 0 || !method.All(char.IsAsciiLetterUpper)) return null;

        string authority;
        int? defaultPort;
        EgressKind kind;
        if (method == "CONNECT")
        {
            (authority, defaultPort, kind) = (target, null, EgressKind.Connect);
        }
        else if (target.StartsWith('/'))
        {
            if (target.StartsWith("//", StringComparison.Ordinal) || parts[2] != "HTTP/1.1") return null;
            return TryHostHeader(span[(lineEnd + 2)..], out var named) ? new ProxyRequest(EgressKind.Http, named, 443, head, after) : null;
        }
        else
        {
            const string scheme = "http://";
            if (!target.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return null;
            var rest = target[scheme.Length..];
            var stop = rest.IndexOfAny(['/', '?', '#']);
            (authority, defaultPort, kind) = (stop < 0 ? rest : rest[..stop], 80, EgressKind.Http);
        }
        return TryAuthority(authority, defaultPort, out var host, out var port) ? new ProxyRequest(kind, host, port, head, after) : null;
    }

    // The one Host of an origin-form head's header lines, which end in the head's blank line. Every line must be a name, a colon and a value
    // with no control character but a tab, and none may be folded, so what this reads as the host is what any reader does.
    private static bool TryHostHeader(ReadOnlySpan<byte> lines, out string host)
    {
        host = "";
        while (true)
        {
            var end = lines.IndexOf("\r\n"u8);
            if (end < 0) return false;
            if (end == 0) return host.Length > 0;
            var line = lines[..end];
            lines = lines[(end + 2)..];
            foreach (var b in line)
                if (b is < 0x20 and not (byte)'\t' or 0x7F) return false;
            var colon = line.IndexOf((byte)':');
            if (colon <= 0) return false;
            foreach (var b in line[..colon])
                if (b is <= 0x20 or > 0x7E) return false;
            if (!Ascii.EqualsIgnoreCase(line[..colon], "host"u8)) continue;
            if (host.Length > 0) return false;
            var value = Encoding.Latin1.GetString(line[(colon + 1)..]).Trim(' ', '\t');
            if (value.StartsWith('[') || !TryAuthority(value, 443, out host, out var port) || port != 443) return false;
        }
    }

    private static bool TryAuthority(string authority, int? defaultPort, out string host, out int port)
    {
        host = "";
        port = 0;
        string portText;
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            if (close < 0) return false;
            host = authority[..(close + 1)];
            var tail = authority[(close + 1)..];
            if (tail.Length == 0) portText = "";
            else if (tail[0] == ':') portText = tail[1..];
            else return false;
            if (!host[1..^1].All(c => char.IsAsciiHexDigit(c) || c is ':' or '.')) return false;
        }
        else
        {
            var colon = authority.IndexOf(':');
            host = colon < 0 ? authority : authority[..colon];
            portText = colon < 0 ? "" : authority[(colon + 1)..];
            if (!host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return false;
        }
        if (host.Length is 0 or > EgressWire.MaxHostLength || host == "[]") return false;
        if (portText.Length == 0 && authority.EndsWith(':')) return false;
        if (portText.Length == 0)
        {
            if (defaultPort is not { } d) return false;
            port = d;
            return true;
        }
        if (portText.Length > 5 || portText[0] == '0' || !portText.All(char.IsAsciiDigit)) return false;
        port = int.Parse(portText, System.Globalization.CultureInfo.InvariantCulture);
        return port <= 65535;
    }
}
