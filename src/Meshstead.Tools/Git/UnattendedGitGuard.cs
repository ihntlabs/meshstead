using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Meshstead.Tools.Git;

/// <summary>
/// Structural broker-level inspection for unattended runs:
/// 1) Parses <c>git-receive-pack</c> pkt-line ref updates (supporting Content-Length, chunked framing, and single-member gzip)
///    while capturing exact raw wire bytes for lossless upstream replay.
/// 2) Validates <c>POST /graphql</c> JSON bodies with a strict JSON + GraphQL lexer to allow read-only queries and block mutations/subscriptions.
/// 3) Extracts the repository default branch from <c>info/refs?service=git-upload-pack</c> <c>symref=HEAD:refs/heads/...</c> capabilities.
/// </summary>
public static class UnattendedGitGuard
{
    public const int MaxReceivePackRawHeaderBytes = 65_536;
    public const int MaxReceivePackDecodedHeaderBytes = 131_072;
    public const int MaxGraphQlBodyBytes = 262_144;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(10);

    private static readonly HashSet<string> ProtectedBranchNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "main", "master", "trunk", "develop", "dev", "staging", "stable", "prod", "production", "gh-pages",
    };

    private static readonly Regex AllowedPullsPath = new(@"^/repos/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+/pulls$", RegexOptions.Compiled);
    private static readonly Regex AllowedIssuesPath = new(@"^/repos/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+/issues$", RegexOptions.Compiled);
    private static readonly Regex AllowedIssueCommentsPath = new(@"^/repos/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+/issues/[0-9]+/comments$", RegexOptions.Compiled);
    private static readonly Regex AllowedPullCommentsPath = new(@"^/repos/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+/pulls/[0-9]+/comments$", RegexOptions.Compiled);
    private static readonly Regex AllowedIssueLabelsPath = new(@"^/repos/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+/issues/[0-9]+/labels$", RegexOptions.Compiled);

    /// <summary>
    /// Calibrated unattended REST API write allowlist: allows opening PRs/draft PRs, opening issues, commenting on issues/PRs,
    /// and adding labels, while continuing to block PR merges, releases, direct contents/git ref writes, and repo mutations.
    /// </summary>
    public static bool IsAllowedUnattendedApiWrite(string method, Uri upstreamUri)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return false;
        var path = upstreamUri.AbsolutePath;
        if (path.Contains('%', StringComparison.Ordinal))
            return false;
        return AllowedPullsPath.IsMatch(path)
            || AllowedIssuesPath.IsMatch(path)
            || AllowedIssueCommentsPath.IsMatch(path)
            || AllowedPullCommentsPath.IsMatch(path)
            || AllowedIssueLabelsPath.IsMatch(path);
    }

    public sealed record ReceivePackVerdict(
        bool Allowed,
        string? Reason,
        IReadOnlyList<string> TargetBranches,
        byte[] BufferedRawBytes);

    public static bool HasMethodOverrideHeader(GitRequestHead head) =>
        head.Headers.Any(h =>
            string.Equals(h.Key, "X-HTTP-Method-Override", StringComparison.OrdinalIgnoreCase)
            || string.Equals(h.Key, "X-Method-Override", StringComparison.OrdinalIgnoreCase));

    public static bool IsProtectedBranchName(string branchName, string? discoveredDefaultBranch = null)
    {
        if (string.IsNullOrWhiteSpace(branchName)) return true;
        if (ProtectedBranchNames.Contains(branchName)) return true;
        if (branchName.StartsWith("release/", StringComparison.OrdinalIgnoreCase)
            || branchName.StartsWith("release-", StringComparison.OrdinalIgnoreCase)
            || branchName.StartsWith("hotfix/", StringComparison.OrdinalIgnoreCase)
            || branchName.StartsWith("hotfix-", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(discoveredDefaultBranch)
            && string.Equals(branchName, discoveredDefaultBranch, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    /// <summary>
    /// Reads and inspects a <c>git-receive-pack</c> POST request body up to the pkt-line flush (<c>0000</c>),
    /// capturing the exact raw framing bytes read from <see cref="GitRequestHead.After"/> + <paramref name="source"/> so
    /// permitted feature-branch pushes can replay the exact raw framing bytes + unread stream upstream.
    /// </summary>
    public static async Task<ReceivePackVerdict> InspectReceivePackHeaderAsync(
        GitRequestHead head,
        Stream source,
        CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ReadBudget);

        var hasContentLength = TryGetSingleContentLength(head, out var contentLength, out var clError);
        var hasTransferEncoding = TryGetChunked(head, out var isChunked, out var teError);
        if (clError is not null || teError is not null || (hasContentLength && hasTransferEncoding))
            return new ReceivePackVerdict(false, "Malformed or ambiguous HTTP framing headers.", [], []);

        if (!hasContentLength && !isChunked)
            return new ReceivePackVerdict(false, "Missing Content-Length or chunked Transfer-Encoding.", [], []);

        if (!TryGetContentEncoding(head, out var isGzip))
            return new ReceivePackVerdict(false, "Unsupported Content-Encoding on git-receive-pack.", [], []);

        using var rawCapture = new MemoryStream();
        var after = head.After;
        var afterOffset = 0;

        async Task<int> ReadRawByteAsync()
        {
            if (rawCapture.Length >= MaxReceivePackRawHeaderBytes)
                throw new InvalidDataException("git-receive-pack header exceeded raw byte limit.");

            int b;
            if (afterOffset < after.Length)
            {
                b = after.Span[afterOffset++];
            }
            else
            {
                var one = new byte[1];
                var n = await source.ReadAsync(one, budget.Token);
                if (n == 0) return -1;
                b = one[0];
            }
            rawCapture.WriteByte((byte)b);
            return b;
        }

        async Task<byte[]> ReadRawExactAsync(int count)
        {
            var buf = new byte[count];
            var off = 0;
            while (off < count)
            {
                if (rawCapture.Length >= MaxReceivePackRawHeaderBytes)
                    throw new InvalidDataException("git-receive-pack header exceeded raw byte limit.");
                int n;
                if (afterOffset < after.Length)
                {
                    n = Math.Min(count - off, after.Length - afterOffset);
                    after.Span.Slice(afterOffset, n).CopyTo(buf.AsSpan(off));
                    afterOffset += n;
                }
                else
                {
                    var want = Math.Min(count - off, MaxReceivePackRawHeaderBytes - (int)rawCapture.Length);
                    n = await source.ReadAsync(buf.AsMemory(off, want), budget.Token);
                    if (n == 0) throw new EndOfStreamException("Unexpected EOF while reading git-receive-pack header.");
                }
                rawCapture.Write(buf, off, n);
                off += n;
            }
            return buf;
        }

        // Decode framing into an encoded payload buffer (which may itself be gzipped) until flush-pkt or EOF.
        var encodedPayload = new List<byte>();
        var chunkRemaining = 0L;
        var framingEnded = false;
        var declaredRemaining = hasContentLength ? contentLength : long.MaxValue;

        async Task<bool> FillMoreFramedPayloadAsync()
        {
            if (framingEnded) return false;
            if (hasContentLength)
            {
                if (declaredRemaining <= 0) { framingEnded = true; return false; }
                var take = (int)Math.Min(4096, Math.Min(declaredRemaining, MaxReceivePackRawHeaderBytes - rawCapture.Length));
                if (take <= 0) throw new InvalidDataException("git-receive-pack header exceeded raw byte limit.");
                // Read what's immediately available from after or 1 chunk from stream
                if (afterOffset < after.Length)
                {
                    var n = (int)Math.Min(take, after.Length - afterOffset);
                    var slice = after.Span.Slice(afterOffset, n).ToArray();
                    afterOffset += n;
                    rawCapture.Write(slice, 0, slice.Length);
                    encodedPayload.AddRange(slice);
                    declaredRemaining -= n;
                    return true;
                }
                var buf = new byte[take];
                var read = await source.ReadAsync(buf, budget.Token);
                if (read == 0) throw new EndOfStreamException("Unexpected EOF in Content-Length body.");
                rawCapture.Write(buf, 0, read);
                encodedPayload.AddRange(buf.AsSpan(0, read).ToArray());
                declaredRemaining -= read;
                return true;
            }

            // Chunked transfer encoding
            if (chunkRemaining == 0)
            {
                var lineBytes = new List<byte>(16);
                while (true)
                {
                    var b = await ReadRawByteAsync();
                    if (b < 0) throw new EndOfStreamException("Unexpected EOF in chunked size line.");
                    if (b == '\r')
                    {
                        var lf = await ReadRawByteAsync();
                        if (lf != '\n') throw new InvalidDataException("Invalid CRLF in chunked framing.");
                        break;
                    }
                    if (lineBytes.Count >= 16) throw new InvalidDataException("Chunk size line too long.");
                    lineBytes.Add((byte)b);
                }
                var sizeStr = Encoding.ASCII.GetString(lineBytes.ToArray());
                if (sizeStr.Length == 0 || !long.TryParse(sizeStr, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var sz) || sz < 0)
                    throw new InvalidDataException("Invalid chunk size.");
                if (sz == 0)
                {
                    var cr = await ReadRawByteAsync();
                    var lf = await ReadRawByteAsync();
                    if (cr != '\r' || lf != '\n') throw new InvalidDataException("Chunked trailers are not allowed.");
                    framingEnded = true;
                    return false;
                }
                chunkRemaining = sz;
            }

            var wantChunk = (int)Math.Min(chunkRemaining, Math.Min(4096, MaxReceivePackRawHeaderBytes - rawCapture.Length));
            if (wantChunk <= 0) throw new InvalidDataException("git-receive-pack header exceeded raw byte limit.");
            var chunkData = await ReadRawExactAsync(wantChunk);
            encodedPayload.AddRange(chunkData);
            chunkRemaining -= wantChunk;
            if (chunkRemaining == 0)
            {
                var cr = await ReadRawByteAsync();
                var lf = await ReadRawByteAsync();
                if (cr != '\r' || lf != '\n') throw new InvalidDataException("Missing CRLF after chunk.");
            }
            return true;
        }

        try
        {
            while (true)
            {
                byte[] currentDecoded;
                if (isGzip)
                {
                    if (!TryDecompressGzipPrefix(encodedPayload.ToArray(), MaxReceivePackDecodedHeaderBytes, out currentDecoded, out var fatal))
                    {
                        if (fatal)
                            return new ReceivePackVerdict(false, "Malformed or multi-member gzip git-receive-pack body.", [], []);
                        currentDecoded = [];
                    }
                }
                else
                {
                    currentDecoded = encodedPayload.ToArray();
                }

                if (TryParsePktLineCommands(currentDecoded, out var complete, out var verdict))
                {
                    if (complete)
                    {
                        // Replay exact raw bytes: unread remainder of `head.After` stays ahead of `source` in `GitRequestContent`!
                        var remainingAfter = after.Slice(afterOffset).ToArray();
                        var totalBuffered = new byte[rawCapture.Length + remainingAfter.Length];
                        rawCapture.Position = 0;
                        _ = rawCapture.Read(totalBuffered, 0, (int)rawCapture.Length);
                        remainingAfter.CopyTo(totalBuffered.AsSpan((int)rawCapture.Length));
                        return verdict! with { BufferedRawBytes = totalBuffered };
                    }
                }
                else if (verdict is { Allowed: false })
                {
                    return verdict;
                }

                if (currentDecoded.Length >= MaxReceivePackDecodedHeaderBytes)
                    return new ReceivePackVerdict(false, "git-receive-pack header exceeded decoded byte limit.", [], []);

                if (!await FillMoreFramedPayloadAsync())
                {
                    // Stream ended before flush-pkt
                    return new ReceivePackVerdict(false, "git-receive-pack body ended before pkt-line flush.", [], []);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OperationCanceledException)
        {
            return new ReceivePackVerdict(false, ex.Message, [], []);
        }
    }

    private static bool TryDecompressGzipPrefix(byte[] compressed, int maxDecoded, out byte[] decoded, out bool fatalError)
    {
        decoded = [];
        fatalError = false;
        if (compressed.Length < 10) return false;
        try
        {
            using var msIn = new MemoryStream(compressed);
            using var gz = new GZipStream(msIn, CompressionMode.Decompress, leaveOpen: true);
            using var msOut = new MemoryStream();
            var buf = new byte[4096];
            while (true)
            {
                var room = maxDecoded - (int)msOut.Length;
                if (room <= 0) break;
                int n;
                try
                {
                    n = gz.Read(buf, 0, Math.Min(buf.Length, room));
                }
                catch (EndOfStreamException)
                {
                    // Partial gzip stream so far; return what we decoded so far.
                    break;
                }
                if (n == 0)
                {
                    // Reject multi-member gzip streams (if extra bytes remain after first member trailer)
                    if (msIn.Position < msIn.Length)
                    {
                        fatalError = true;
                        return false;
                    }
                    break;
                }
                msOut.Write(buf, 0, n);
            }
            decoded = msOut.ToArray();
            return true;
        }
        catch (InvalidDataException)
        {
            fatalError = true;
            return false;
        }
    }

    private static bool TryParsePktLineCommands(byte[] data, out bool complete, out ReceivePackVerdict? verdict)
    {
        complete = false;
        verdict = null;
        var pos = 0;
        var branches = new List<string>();
        var sawCapabilities = false;

        while (true)
        {
            if (pos + 4 > data.Length)
                return false;

            var lenHex = Encoding.ASCII.GetString(data, pos, 4);
            if (!int.TryParse(lenHex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var pktLen) || pktLen < 0)
            {
                verdict = new ReceivePackVerdict(false, "Malformed pkt-line length.", [], []);
                return false;
            }
            pos += 4;

            if (pktLen == 0)
            {
                // Flush-pkt `0000`: end of command section!
                complete = true;
                verdict = new ReceivePackVerdict(true, null, branches, []);
                return true;
            }

            if (pktLen < 4 || pktLen > 65520)
            {
                verdict = new ReceivePackVerdict(false, "Invalid pkt-line packet length.", [], []);
                return false;
            }

            var payloadLen = pktLen - 4;
            if (pos + payloadLen > data.Length)
                return false;

            var lineBytes = data.AsSpan(pos, payloadLen);
            pos += payloadLen;

            // Capabilities appear after `\0` on the first command line
            var nul = lineBytes.IndexOf((byte)0);
            if (nul >= 0)
            {
                var caps = Encoding.UTF8.GetString(lineBytes[(nul + 1)..]);
                if (!sawCapabilities)
                {
                    sawCapabilities = true;
                    if (caps.Contains("push-cert", StringComparison.OrdinalIgnoreCase))
                    {
                        verdict = new ReceivePackVerdict(false, "Signed push-cert payloads are blocked under unattended guard.", [], []);
                        return false;
                    }
                }
                lineBytes = lineBytes[..nul];
            }

            var line = Encoding.UTF8.GetString(lineBytes).TrimEnd('\n', '\r');
            if (line.StartsWith("shallow ", StringComparison.Ordinal))
                continue;

            var parts = line.Split(' ', 3, StringSplitOptions.None);
            if (parts.Length != 3 || !IsHexOid(parts[0]) || !IsHexOid(parts[1]))
            {
                verdict = new ReceivePackVerdict(false, "Malformed git-receive-pack ref update command.", [], []);
                return false;
            }

            var newOid = parts[1];
            var refName = parts[2];

            if (IsAllZeros(newOid))
            {
                verdict = new ReceivePackVerdict(false, $"Ref deletion ({refName}) is blocked by the unattended guard.", [], []);
                return false;
            }

            if (!refName.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                verdict = new ReceivePackVerdict(false, $"Ref '{refName}' is outside refs/heads/ and blocked by the unattended guard.", [], []);
                return false;
            }

            var branch = refName["refs/heads/".Length..];
            if (IsProtectedBranchName(branch))
            {
                verdict = new ReceivePackVerdict(false, $"Push to protected branch '{branch}' is blocked by the unattended guard.", [], []);
                return false;
            }

            branches.Add(branch);
        }
    }

    private static bool IsHexOid(string s)
    {
        if (s.Length is not (40 or 64)) return false;
        foreach (var ch in s)
        {
            if (!Uri.IsHexDigit(ch)) return false;
        }
        return true;
    }

    private static bool IsAllZeros(string s) => s.All(c => c == '0');

    /// <summary>
    /// Reads a bounded HTTP request body (up to <paramref name="maxBytes"/>) using <see cref="GitRequestHead"/> framing.
    /// </summary>
    public static async Task<(bool Ok, byte[] Body, string? Error)> ReadBoundedBodyAsync(
        GitRequestHead head,
        Stream source,
        int maxBytes,
        CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ReadBudget);

        var hasContentLength = TryGetSingleContentLength(head, out var contentLength, out var clError);
        var hasTransferEncoding = TryGetChunked(head, out var isChunked, out var teError);
        if (clError is not null || teError is not null || (hasContentLength && hasTransferEncoding))
            return (false, [], "Malformed or ambiguous HTTP framing headers.");
        if (!hasContentLength && !isChunked)
            return (false, [], "Missing framing headers.");
        if (hasContentLength && contentLength > maxBytes)
            return (false, [], "Request body exceeds maximum allowed size.");

        try
        {
            using var content = hasContentLength
                ? GitRequestContent.ForLength(head.After, source, contentLength)
                : GitRequestContent.ForChunked(head.After, source);
            await using var stream = await content.ReadAsStreamAsync(budget.Token);
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(buf, budget.Token)) > 0)
            {
                if (ms.Length + n > maxBytes)
                    return (false, [], "Request body exceeds maximum allowed size.");
                ms.Write(buf, 0, n);
            }
            return (true, ms.ToArray(), null);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or OperationCanceledException)
        {
            return (false, [], ex.Message);
        }
    }

    /// <summary>
    /// Validates a <c>POST /graphql</c> JSON payload: rejects non-identity encoding, arrays, duplicate <c>query</c> keys,
    /// non-string queries, and any GraphQL document containing <c>mutation</c> or <c>subscription</c> top-level operations.
    /// </summary>
    public static bool IsReadOnlyGraphQlRequest(ReadOnlySpan<byte> bodyBytes, string? contentEncoding = null, Uri? upstreamUri = null)
    {
        if (upstreamUri is not null && !string.IsNullOrEmpty(upstreamUri.Query))
            return false;
        if (!string.IsNullOrWhiteSpace(contentEncoding) && !string.Equals(contentEncoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
            return false;
        if (bodyBytes.IsEmpty || bodyBytes.Length > MaxGraphQlBodyBytes)
            return false;

        string? query = null;
        var seenQueryKey = false;
        try
        {
            var reader = new Utf8JsonReader(bodyBytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, MaxDepth = 32 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    return false;

                var propName = reader.GetString();
                if (!reader.Read()) return false;

                if (string.Equals(propName, "query", StringComparison.Ordinal))
                {
                    if (seenQueryKey || reader.TokenType != JsonTokenType.String)
                        return false;
                    seenQueryKey = true;
                    query = reader.GetString();
                }
                else if (propName is "variables" or "operationName")
                {
                    reader.Skip();
                }
                else
                {
                    // Fail closed on unexpected top-level keys (e.g. Rails/GitLab _json multiplex)
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(query))
            return false;

        return IsReadOnlyGraphQlDocument(query);
    }

    /// <summary>
    /// Strict GraphQL lexer checking top-level definitions (at brace depth 0): allows only shorthand <c>{ ... }</c>,
    /// <c>query</c>, and <c>fragment</c> definitions while skipping comments and string/block-string literals.
    /// </summary>
    public static bool IsReadOnlyGraphQlDocument(string document)
    {
        var i = 0;
        if (document.Length > 0 && document[0] == '\uFEFF')
            i = 1;

        var depth = 0;
        var parenDepth = 0;
        var sawOperation = false;
        var inAllowedHeader = false;

        while (i < document.Length)
        {
            var ch = document[i];

            // Skip whitespace & GraphQL insignificant commas
            if (char.IsWhiteSpace(ch) || ch == ',')
            {
                i++;
                continue;
            }

            // Skip # line comments
            if (ch == '#')
            {
                while (i < document.Length && document[i] is not ('\n' or '\r'))
                    i++;
                continue;
            }

            // Skip block strings """...""" and single-line strings "..."
            if (ch == '"')
            {
                if (i + 2 < document.Length && document[i + 1] == '"' && document[i + 2] == '"')
                {
                    i += 3;
                    while (i < document.Length)
                    {
                        if (document[i] == '\\' && i + 3 < document.Length && document[i + 1] == '"' && document[i + 2] == '"' && document[i + 3] == '"')
                        {
                            i += 4;
                            continue;
                        }
                        if (i + 2 < document.Length && document[i] == '"' && document[i + 1] == '"' && document[i + 2] == '"')
                        {
                            i += 3;
                            break;
                        }
                        i++;
                    }
                }
                else
                {
                    i++;
                    while (i < document.Length)
                    {
                        if (document[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        if (document[i] == '"')
                        {
                            i++;
                            break;
                        }
                        if (document[i] is '\r' or '\n')
                            return false;
                        i++;
                    }
                }
                continue;
            }

            if (ch == '(')
            {
                if (depth == 0 && !inAllowedHeader) return false;
                parenDepth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                if (depth == 0 && parenDepth == 0) return false;
                if (parenDepth > 0) parenDepth--;
                i++;
                continue;
            }

            if (ch == '{')
            {
                if (depth == 0 && parenDepth == 0)
                {
                    inAllowedHeader = false;
                    sawOperation = true;
                }
                depth++;
                i++;
                continue;
            }

            if (ch == '}')
            {
                if (depth == 0) return false;
                depth--;
                i++;
                continue;
            }

            if (depth == 0 && parenDepth == 0)
            {
                if (!inAllowedHeader)
                {
                    if (char.IsLetter(ch) || ch == '_')
                    {
                        var start = i;
                        while (i < document.Length && (char.IsLetterOrDigit(document[i]) || document[i] == '_'))
                            i++;
                        var ident = document[start..i];
                        if (ident is "query" or "fragment")
                        {
                            inAllowedHeader = true;
                            continue;
                        }
                    }
                    // Blocks mutation, subscription, schema, type, extend, etc. at depth 0
                    return false;
                }

                // Inside an allowed `query` or `fragment` header before `{` (e.g. name, ($x: String = "..."), on Type, @dir)
                i++;
                continue;
            }

            i++;
        }

        return sawOperation && depth == 0 && parenDepth == 0 && !inAllowedHeader;
    }

    public static bool TryParseDefaultBranchFromInfoRefs(string infoRefsBody, out string? defaultBranch)
    {
        defaultBranch = null;
        var idx = infoRefsBody.IndexOf("symref=HEAD:refs/heads/", StringComparison.Ordinal);
        if (idx < 0) return false;
        var start = idx + "symref=HEAD:refs/heads/".Length;
        var end = start;
        while (end < infoRefsBody.Length && !char.IsWhiteSpace(infoRefsBody[end]) && infoRefsBody[end] != '\0')
            end++;
        if (end <= start) return false;
        defaultBranch = infoRefsBody[start..end];
        return true;
    }

    private static bool TryGetSingleContentLength(GitRequestHead head, out long length, out string? error)
    {
        length = 0;
        error = null;
        string? raw = null;
        foreach (var h in head.Headers)
        {
            if (!string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (raw is not null) { error = "Duplicate Content-Length"; return false; }
            raw = h.Value.Trim();
        }
        if (raw is null) return false;
        if (!long.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out length) || length < 0)
        {
            error = "Invalid Content-Length";
            return false;
        }
        return true;
    }

    private static bool TryGetChunked(GitRequestHead head, out bool isChunked, out string? error)
    {
        isChunked = false;
        error = null;
        foreach (var h in head.Headers)
        {
            if (!string.Equals(h.Key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(h.Value.Trim(), "chunked", StringComparison.OrdinalIgnoreCase))
            {
                error = "Unsupported Transfer-Encoding";
                return false;
            }
            isChunked = true;
        }
        return isChunked;
    }

    private static bool TryGetContentEncoding(GitRequestHead head, out bool isGzip)
    {
        isGzip = false;
        foreach (var h in head.Headers)
        {
            if (!string.Equals(h.Key, "Content-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            var val = h.Value.Trim();
            if (string.Equals(val, "gzip", StringComparison.OrdinalIgnoreCase)) { isGzip = true; continue; }
            if (string.Equals(val, "identity", StringComparison.OrdinalIgnoreCase) || val.Length == 0) continue;
            return false;
        }
        return true;
    }
}
