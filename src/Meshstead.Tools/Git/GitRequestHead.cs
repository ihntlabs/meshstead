namespace Meshstead.Tools.Git;

/// <summary>
/// One bounded workspace request head as the core's broker reads it: the request line's three tokens, its header lines in arrival
/// order (duplicates kept, so duplicate framing headers are visible), and <see cref="After"/>, every byte the reader took past the
/// head's blank line. <see cref="GitRequestContent"/> consumes <see cref="After"/> before the body source, so a coalesced head+body
/// write cannot lose the first body bytes. The head is structural only: whether it is one of the four allowlisted rows is
/// <see cref="GitSmartRequest"/>'s decision.
/// </summary>
public sealed class GitRequestHead
{
    public GitRequestHead(
        string method,
        string target,
        string version,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        ReadOnlyMemory<byte> after)
    {
        ArgumentNullException.ThrowIfNull(headers);
        Method = method;
        Target = target;
        Version = version;
        Headers = headers;
        After = after;
    }

    /// <summary>The request method token, such as <c>GET</c>.</summary>
    public string Method { get; }

    /// <summary>The raw target of the request line: absolute-form <c>http://host:port/path</c> text, never normalized.</summary>
    public string Target { get; }

    /// <summary>The version token of the request line, such as <c>HTTP/1.1</c>, carried through unread.</summary>
    public string Version { get; }

    /// <summary>The header lines in arrival order, name and value, duplicates kept.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }

    /// <summary>Every byte read past the head's blank line: the start of the body, or a pipelined request that is never consumed.</summary>
    public ReadOnlyMemory<byte> After { get; }
}
