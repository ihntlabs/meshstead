using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;

namespace Meshstead.Tools.Git;

/// <summary>
/// The broker's writer for one upstream response: it becomes one honest HTTP/1.1 answer to the workspace. Status and end-to-end
/// headers pass byte-preserved; hop-by-hop headers never appear; every final response says <c>Connection: close</c> (never the
/// local interim <c>100 Continue</c>). A declared length is preserved exactly and read exactly - a short upstream end leaves the
/// response incomplete, never completed. A chunked response is re-chunked, its terminating zero written only after a clean end. A
/// body with neither framing is refused as a fixed 502, because close-delimited output is not an option: the sandbox relay would
/// turn the close into a clean workspace end, so an unframed truncation would look complete. A <c>Location</c> at a host the caller
/// names is rewritten to the workspace transport prefix so the follow-up is checked and signed afresh; any other passes
/// unchanged and never inherits the credential. After the final response the caller shuts the send side and drains a bounded
/// amount (see <see cref="DrainAsync"/>).
/// </summary>
public sealed class GitResponseWriter
{
    /// <summary>The most unread workspace bytes drained after a final response; the guard is a best effort, not a guarantee.</summary>
    public const int DrainBytes = 16 * 1024;

    /// <summary>The drain's whole budget: one deadline covers every read together, not one second per read.</summary>
    public static readonly TimeSpan DrainIdle = TimeSpan.FromSeconds(1);

    /// <summary>The fixed sentence of the 502 an upstream failure or unframed response answers; no upstream text is ever echoed.</summary>
    public const string UpstreamFailed = "the git provider could not be reached";

    private const int BufferBytes = 64 * 1024;

    private static readonly string[] HopByHop =
        ["connection", "keep-alive", "proxy-authenticate", "proxy-authorization", "te", "trailer", "transfer-encoding", "upgrade"];

    private readonly string _gitHost;
    private readonly TimeProvider _time;
    private readonly TimeSpan _idle;
    private readonly string _upstreamFailed;

    public GitResponseWriter(string gitHost, TimeProvider time, TimeSpan idle, string? upstreamFailed = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(gitHost);
        ArgumentNullException.ThrowIfNull(time);
        _gitHost = gitHost;
        _time = time;
        _idle = idle;
        _upstreamFailed = upstreamFailed ?? UpstreamFailed;
    }

    /// <summary>The one local interim: exactly this line, with no <c>Connection</c> header, sent only after validation and signing.</summary>
    public Task WriteContinueAsync(Stream workspace, CancellationToken ct) =>
        WriteAllAsync(workspace, "HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);

    /// <summary>A fixed final response: the status, a declared-length fixed-text body, and <c>Connection: close</c>.</summary>
    public async Task RefuseAsync(Stream workspace, string status, string sentence, CancellationToken ct)
    {
        var body = Encoding.ASCII.GetBytes(sentence + "\n");
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await WriteAllAsync(workspace, [.. head, .. body], ct);
    }

    /// <summary>The final response of a Git request: a <c>Location</c> at the provider's Git host is rewritten to the workspace's transport.</summary>
    public Task<EgressEnd> WriteAsync(HttpResponseMessage upstream, Uri upstreamUri, Stream workspace, CancellationToken ct) =>
        WriteAsync(upstream, upstreamUri, workspace, HttpMethod.Get, uri => string.Equals(uri.Host, _gitHost, StringComparison.OrdinalIgnoreCase), ct);

    /// <summary>
    /// Writes <paramref name="upstream"/>'s final response to <paramref name="workspace"/>: <see cref="EgressEnd.Closed"/> on a
    /// clean or truncated completion, <see cref="EgressEnd.Idle"/> when the upstream stalled past the idle limit. A cancellation
    /// of <paramref name="ct"/> (a cut, the command stopping) propagates: the caller ends the exchange, never a complete response.
    /// <paramref name="method"/> is the request's: a <c>HEAD</c>'s answer has no body, whatever framing it names.
    /// <paramref name="rewriteLocationTo"/> says which hosts a <c>Location</c> is rewritten for; null rewrites none.
    /// </summary>
    public async Task<EgressEnd> WriteAsync(HttpResponseMessage upstream, Uri upstreamUri, Stream workspace, HttpMethod method,
        Func<Uri, bool>? rewriteLocationTo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        ArgumentNullException.ThrowIfNull(upstreamUri);
        ArgumentNullException.ThrowIfNull(workspace);

        var status = (int)upstream.StatusCode;
        var bodyless = status is >= 100 and < 200 or 204 or 304;
        // A HEAD's length is the one its GET would have: it stays in the head, and no body follows it.
        long? declared = bodyless ? null : upstream.Content.Headers.ContentLength;
        bodyless |= method == HttpMethod.Head;
        var chunked = !bodyless && declared is null && upstream.Headers.TransferEncodingChunked == true;
        if (!bodyless && declared is null && !chunked)
        {
            // Neither a length nor chunked framing: relaying to the close would look complete at the workspace.
            await RefuseAsync(workspace, "502 Bad Gateway", _upstreamFailed, ct);
            return EgressEnd.Closed;
        }

        var head = new StringBuilder();
        head.Append($"HTTP/1.1 {status} {upstream.ReasonPhrase ?? upstream.StatusCode.ToString()}\r\n");
        // A Connection header nominates further header names as hop-by-hop: those names are stripped
        // from the response headers and the content headers alike, never forwarded to the workspace.
        HashSet<string>? nominated = null;
        if (upstream.Headers.TryGetValues("Connection", out var connectionValues))
        {
            foreach (var value in connectionValues)
                foreach (var token in value.Split(','))
                {
                    var name = token.Trim();
                    if (name.Length > 0) (nominated ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(name);
                }
        }
        foreach (var (name, values) in upstream.Headers)
        {
            if (IsHopByHop(name) || nominated?.Contains(name) == true) continue;
            foreach (var value in values)
                head.Append(name).Append(": ").Append(string.Equals(name, "Location", StringComparison.OrdinalIgnoreCase)
                    && rewriteLocationTo is not null
                    ? RewriteLocation(value, upstreamUri, rewriteLocationTo)
                    : value).Append("\r\n");
        }
        if (upstream.Content is { } content)
        {
            foreach (var (name, values) in content.Headers)
            {
                if (IsHopByHop(name) || nominated?.Contains(name) == true ||
                    name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var value in values) head.Append(name).Append(": ").Append(value).Append("\r\n");
            }
        }
        if (declared is { } length) head.Append($"Content-Length: {length}\r\n");
        else if (chunked) head.Append("Transfer-Encoding: chunked\r\n");
        head.Append("Connection: close\r\n\r\n");
        await WriteAllAsync(workspace, Encoding.ASCII.GetBytes(head.ToString()), ct);
        if (bodyless) return EgressEnd.Closed;

        var source = await upstream.Content.ReadAsStreamAsync(ct);
        return chunked ? await CopyChunkedAsync(source, workspace, ct) : await CopyDeclaredAsync(source, workspace, declared!.Value, ct);
    }

    /// <summary>
    /// Writes <paramref name="upstream"/>'s final response to <paramref name="workspace"/> while scrubbing every pattern in
    /// <paramref name="scrubber"/> from status reason phrases, forwarded headers, and the (decompressed if needed) streaming
    /// body emitted with <c>Transfer-Encoding: chunked</c> and <c>Connection: close</c>. Fails closed with <c>502 Bad Gateway</c>
    /// if the response carries an unrecognized <c>Content-Encoding</c> or lacks both <c>Content-Length</c> and chunked framing.
    /// </summary>
    public async Task<EgressEnd> WriteScrubbedAsync(
        HttpResponseMessage upstream,
        Uri upstreamUri,
        Stream workspace,
        HttpMethod method,
        SecretResponseScrubber scrubber,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        ArgumentNullException.ThrowIfNull(upstreamUri);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(scrubber);

        var status = (int)upstream.StatusCode;
        var bodyless = status is >= 100 and < 200 or 204 or 304;
        long? declared = bodyless ? null : upstream.Content.Headers.ContentLength;
        bodyless |= method == HttpMethod.Head;
        var chunked = !bodyless && declared is null && upstream.Headers.TransferEncodingChunked == true;
        if (!bodyless && declared is null && !chunked)
        {
            await RefuseAsync(workspace, "502 Bad Gateway", _upstreamFailed, ct);
            return EgressEnd.Closed;
        }

        List<string>? encodings = null;
        if (!bodyless && upstream.Content is not null && upstream.Content.Headers.TryGetValues("Content-Encoding", out var rawEncodings))
        {
            encodings = [];
            foreach (var raw in rawEncodings)
            {
                foreach (var token in raw.Split(','))
                {
                    var norm = token.Trim().ToLowerInvariant();
                    if (norm.Length == 0 || norm == "identity") continue;
                    if (norm is not ("gzip" or "x-gzip" or "deflate" or "br"))
                    {
                        // Fail closed: cannot safely inspect/scrub an unknown encoding.
                        await RefuseAsync(workspace, "502 Bad Gateway", _upstreamFailed, ct);
                        return EgressEnd.Closed;
                    }
                    encodings.Add(norm);
                }
            }
        }

        var reason = scrubber.ScrubHeaderValue(upstream.ReasonPhrase ?? upstream.StatusCode.ToString());
        var head = new StringBuilder();
        head.Append($"HTTP/1.1 {status} {reason}\r\n");

        HashSet<string>? nominated = null;
        if (upstream.Headers.TryGetValues("Connection", out var connectionValues))
        {
            foreach (var value in connectionValues)
            {
                foreach (var token in value.Split(','))
                {
                    var name = token.Trim();
                    if (name.Length > 0) (nominated ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(name);
                }
            }
        }

        foreach (var (name, values) in upstream.Headers)
        {
            if (IsHopByHop(name) || nominated?.Contains(name) == true) continue;
            foreach (var value in values)
                head.Append(name).Append(": ").Append(scrubber.ScrubHeaderValue(value)).Append("\r\n");
        }

        if (upstream.Content is { } content)
        {
            foreach (var (name, values) in content.Headers)
            {
                if (IsHopByHop(name) || nominated?.Contains(name) == true
                    || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || (!bodyless && name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)))
                    continue;
                foreach (var value in values)
                    head.Append(name).Append(": ").Append(scrubber.ScrubHeaderValue(value)).Append("\r\n");
            }
        }

        if (bodyless)
        {
            if (declared is { } headLength) head.Append($"Content-Length: {headLength}\r\n");
        }
        else
        {
            head.Append("Transfer-Encoding: chunked\r\n");
        }

        head.Append("Connection: close\r\n\r\n");
        await WriteAllAsync(workspace, Encoding.ASCII.GetBytes(head.ToString()), ct);
        if (bodyless) return EgressEnd.Closed;

        var rawSource = await upstream.Content!.ReadAsStreamAsync(ct);
        SecretResponseScrubber.ExactLengthStream? exact = null;
        Stream decoded = rawSource;
        List<Stream>? wrappers = null;

        try
        {
            if (declared is { } expectedBytes)
            {
                exact = new SecretResponseScrubber.ExactLengthStream(rawSource, expectedBytes);
                decoded = exact;
            }

            if (encodings is { Count: > 0 })
            {
                wrappers = new List<Stream>(encodings.Count * 2);
                // Unwrap encodings in reverse order of application (last applied is outermost).
                for (var i = encodings.Count - 1; i >= 0; i--)
                {
                    Stream next;
                    switch (encodings[i])
                    {
                        case "gzip" or "x-gzip":
                            next = new SecretResponseScrubber.StrictGZipStream(decoded);
                            break;
                        case "deflate":
                        {
                            // HTTP Content-Encoding: deflate is RFC 1950 (zlib-wrapped) by spec, though some servers
                            // emit raw RFC 1951 deflate. Peek up to 2 bytes to detect a valid zlib header.
                            var peek = new byte[2];
                            var peeked = 0;
                            while (peeked < 2)
                            {
                                using var idleOut = new CancellationTokenSource(_idle, _time);
                                using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
                                int n;
                                try
                                {
                                    n = await decoded.ReadAsync(peek.AsMemory(peeked, 2 - peeked), read.Token);
                                }
                                catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
                                {
                                    return EgressEnd.Idle;
                                }
                                catch (Exception e) when (e is IOException or InvalidDataException)
                                {
                                    return EgressEnd.Closed;
                                }
                                if (n == 0) break;
                                peeked += n;
                            }
                            var prefixed = new SecretResponseScrubber.PrefixedStream(peek, peeked, decoded);
                            wrappers.Add(prefixed);
                            var isZlib = peeked == 2
                                && (peek[0] & 0x0F) == 0x08
                                && (peek[0] >> 4) <= 7
                                && (((peek[0] << 8) + peek[1]) % 31) == 0;
                            next = isZlib
                                ? new SecretResponseScrubber.StrictZLibStream(prefixed)
                                : new DeflateStream(prefixed, CompressionMode.Decompress, leaveOpen: true);
                            break;
                        }
                        case "br":
                            next = new SecretResponseScrubber.StrictBrotliStream(decoded);
                            break;
                        default:
                            throw new InvalidOperationException($"Unsupported encoding '{encodings[i]}'.");
                    }
                    wrappers.Add(next);
                    decoded = next;
                }
            }

            var outcome = await scrubber.ScrubToChunksAsync(
                decoded,
                async (chunkBytes, token) =>
                {
                    var chunkHead = Encoding.ASCII.GetBytes($"{chunkBytes.Length:x}\r\n");
                    await workspace.WriteAsync(chunkHead, token);
                    await workspace.WriteAsync(chunkBytes, token);
                    await workspace.WriteAsync("\r\n"u8.ToArray(), token);
                    await workspace.FlushAsync(token);
                },
                _time,
                _idle,
                ct);

            if (outcome == SecretResponseScrubber.ScrubStreamOutcome.Idle)
                return EgressEnd.Idle;
            if (outcome != SecretResponseScrubber.ScrubStreamOutcome.Completed)
                return EgressEnd.Closed;

            // If a decompressor stopped before exhausting a declared Content-Length (e.g. truncated after a member),
            // verify the remaining raw bytes exist before writing the terminating zero chunk.
            if (exact is not null && exact.Remaining > 0)
            {
                var drainBuf = new byte[4096];
                while (exact.Remaining > 0)
                {
                    using var idleOut = new CancellationTokenSource(_idle, _time);
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
                    try
                    {
                        var n = await exact.ReadAsync(drainBuf, read.Token);
                        if (n == 0) break;
                    }
                    catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        return EgressEnd.Idle;
                    }
                    catch (IOException)
                    {
                        return EgressEnd.Closed;
                    }
                }
            }

            await WriteAllAsync(workspace, "0\r\n\r\n"u8.ToArray(), ct);
            return EgressEnd.Closed;
        }
        finally
        {
            if (wrappers is not null)
            {
                for (var i = wrappers.Count - 1; i >= 0; i--)
                    await wrappers[i].DisposeAsync();
            }
            if (exact is not null)
                await exact.DisposeAsync();
        }
    }

    /// <summary>
    /// After the final response: half-close the send side when the workspace is a socket, then drain at most <see cref="DrainBytes"/>
    /// unread bytes for at most <see cref="DrainIdle"/> of the supplied clock in total (one deadline for the whole drain, not one
    /// per read), so queued workspace bytes are not turned into a reset that could clobber the response and a trickling peer cannot
    /// stretch the drain. The drain is a best-effort guard for the core-sandbox hop, not a guarantee for an arbitrarily large unread
    /// body; complete response framing remains the only success signal.
    /// </summary>
    public async Task DrainAsync(Stream workspace, CancellationToken ct)
    {
        if (workspace is NetworkStream network)
        {
            try
            {
                network.Socket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // The other side is already gone; the drain below ends on its own.
            }
        }

        // One deadline for the whole drain: a peer trickling a byte before each read's timeout
        // must not be able to stretch the drain past the single-second budget.
        using var deadline = new CancellationTokenSource(DrainIdle, _time);
        var buffer = new byte[DrainBytes];
        var left = DrainBytes;
        while (left > 0)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            int n;
            try
            {
                n = await workspace.ReadAsync(buffer.AsMemory(0, Math.Min(left, buffer.Length)), read.Token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            if (n <= 0) return;
            left -= n;
        }
    }

    private async Task<EgressEnd> CopyDeclaredAsync(Stream source, Stream workspace, long length, CancellationToken ct)
    {
        var left = length;
        var buffer = new byte[BufferBytes];
        while (left > 0)
        {
            using var idleOut = new CancellationTokenSource(_idle, _time);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
            int n;
            try
            {
                n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), read.Token);
            }
            catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return EgressEnd.Idle;
            }
            catch (IOException)
            {
                return EgressEnd.Closed; // the upstream ended early: the close is not a completion
            }
            if (n == 0) return EgressEnd.Closed;
            await workspace.WriteAsync(buffer.AsMemory(0, n), ct);
            left -= n;
        }
        return EgressEnd.Closed;
    }

    private async Task<EgressEnd> CopyChunkedAsync(Stream source, Stream workspace, CancellationToken ct)
    {
        var buffer = new byte[BufferBytes];
        while (true)
        {
            using var idleOut = new CancellationTokenSource(_idle, _time);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
            int n;
            try
            {
                n = await source.ReadAsync(buffer, read.Token);
            }
            catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return EgressEnd.Idle;
            }
            catch (IOException)
            {
                return EgressEnd.Closed; // no terminating zero after a failed upstream
            }
            if (n == 0)
            {
                // Clean end only: the terminating zero chunk is written here and nowhere else.
                await WriteAllAsync(workspace, "0\r\n\r\n"u8.ToArray(), ct);
                return EgressEnd.Closed;
            }
            var head = Encoding.ASCII.GetBytes($"{n:x}\r\n");
            await WriteAllAsync(workspace, [.. head, .. buffer.AsMemory(0, n).ToArray(), .. "\r\n"u8.ToArray()], ct);
        }
    }

    /// <summary>
    /// A <paramref name="location"/> at a host <paramref name="rewriteTo"/> takes, relative or absolute, as the workspace transport prefix
    /// (<c>http://host:443/</c>) so the follow-up reaches the broker and is checked and signed afresh; anything else -
    /// another host, another scheme, a userinfo, another port - passes unchanged and never inherits the credential.
    /// </summary>
    internal static string RewriteLocation(string location, Uri upstreamUri, Func<Uri, bool> rewriteTo)
    {
        if (!Uri.TryCreate(upstreamUri, location, out var resolved)) return location;
        if (resolved.Scheme != Uri.UriSchemeHttps) return location;
        if (!string.IsNullOrEmpty(resolved.UserInfo) || resolved.Port != 443) return location;
        if (!rewriteTo(resolved)) return location;
        return $"http://{resolved.Host}:443{resolved.PathAndQuery}{resolved.Fragment}";
    }

    private static bool IsHopByHop(string name)
    {
        foreach (var hop in HopByHop)
            if (name.Equals(hop, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static async Task WriteAllAsync(Stream workspace, byte[] bytes, CancellationToken ct) =>
        await workspace.WriteAsync(bytes, ct);
}
