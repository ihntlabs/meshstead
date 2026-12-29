using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Sandbox.Protocol;

/// <summary>What a workspace asked its proxy for: a tunnel (<c>CONNECT host:port</c>), or an absolute-form plain-http request.</summary>
public enum EgressKind { Connect, Http }

/// <summary>
/// One connection out of a workspace, as the sandbox service frames it for the core: the key of the socket it arrived on (never a
/// key the workspace sent), what it asked for, and where. The egress token travels beside it on the wire and is never part of it, so
/// no printed or logged preamble can hold the token. <see cref="Host"/> is as the workspace wrote it and may carry a secret; it is
/// never written to a log as it is (the core writes "(a name carrying a key)" for one that does), so the record's printed form leaves it out.
/// </summary>
public sealed record EgressPreamble(string Key, EgressKind Kind, string Host, int Port)
{
    /// <summary>Every member but <see cref="Host"/>, which may carry a secret, so no log template or exception message prints it.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Key = ").Append(Key).Append(", Kind = ").Append(Kind).Append(", Port = ").Append(Port);
        return true;
    }
}

/// <summary>
/// Why the core refused a connection, or the sandbox service refused it before asking. Sent on the wire by name
/// (<see cref="EgressWire.FormatAnswer"/>), so a member is never renamed, which is also how a stored network-use row names it (a
/// name, never a number). Each has one sentence
/// (<see cref="EgressWire.Says"/>), which the sandbox sends as its 403 body and the Network line shows after "refused:".
/// </summary>
public enum EgressRefusal
{
    /// <summary>
    /// Workspace network is off for the org (one switch for private chats and shared rooms), the command's room is gone or being deleted,
    /// or the workspace is one that never has network (a scratch run's).
    /// </summary>
    Off,
    /// <summary>No command of the workspace was running.</summary>
    NoCommand,
    /// <summary>Over the workspace's attempt rate; answered before any other work.</summary>
    TooFast,
    /// <summary>A plain-http request: only <c>CONNECT</c> is open.</summary>
    HttpNotOpen,
    /// <summary>A closed port. Its figure is the port.</summary>
    Port,
    /// <summary>The name answered an address on the local network or a special one.</summary>
    Local,
    /// <summary>The name answered only IPv6 addresses, or was an IPv6 literal.</summary>
    IPv6,
    /// <summary>The name has no address.</summary>
    NoAddress,
    /// <summary>The name carries something shaped like a known secret; the host is never written down.</summary>
    CarriesKey,
    /// <summary>Too many connections of the workspace were already open. Its figure is that limit.</summary>
    TooMany,
    /// <summary>The sandbox service could not read the proxy request.</summary>
    BadRequest,
    /// <summary>The host, or the core, did not answer in time. Its figure is the seconds waited.</summary>
    Unreachable,
    /// <summary>
    /// A connected Git provider's credential is unavailable (its secret no longer opens, its connection was revoked, or the store
    /// could not be read): the person reconnects it in Settings, Connections. Fixed text only; nothing of the credential or the provider.
    /// </summary>
    GitUnavailable,
    /// <summary>
    /// Concurrent commands of the workspace disagree about the Git credential (a command is still resolving, a window names no
    /// descriptor next to one that does, or the windows name different connections): trying again when the other command ends may help.
    /// </summary>
    GitAmbiguous,
    /// <summary>
    /// A brokered connection carried a request that is not one of the allowlisted Git smart-HTTP operations: nothing was forwarded.
    /// The broker (not this gate) makes this refusal.
    /// </summary>
    GitRefused,
    /// <summary>
    /// A brokered connection carried a request to a provider's API that is not one the broker signs: nothing was forwarded. The broker
    /// makes this refusal.
    /// </summary>
    ApiRefused,

    /// <summary>
    /// The org's workspace network is in allow-list mode and this host is not matched by an enabled preset or custom allow-list entry.
    /// </summary>
    NotAllowed,

    /// <summary>
    /// Refused by the unattended code-ship guardrail (protected/default branch push, PR merge, release, or repo-write API call).
    /// </summary>
    UnattendedGuard,

    /// <summary>
    /// A request carried a host-bound secret placeholder to a host outside the secret's allowed hosts.
    /// </summary>
    SecretHostMismatch,

    /// <summary>
    /// The connected account's access token expired and could not be refreshed; the person must reconnect it.
    /// </summary>
    SecretRefreshFailed,

    /// <summary>
    /// A request placed a host-bound secret placeholder in a URL or body without per-secret opt-in enabled.
    /// </summary>
    SecretLocationNotAllowed,
}

/// <summary>
/// The core's answer to a preamble: <see cref="Ok"/> (the tunnel is open and bytes follow), or a refusal made by <see cref="No"/>. Only
/// those two make one, and <see cref="No"/> refuses a figure that does not fit the code, so every answer can be written and said.
/// </summary>
public sealed record EgressAnswer
{
    private EgressAnswer(EgressRefusal? refused, int figure) => (Refused, Figure) = (refused, figure);

    /// <summary>The connection is allowed.</summary>
    public static EgressAnswer Ok { get; } = new(null, 0);

    /// <summary>
    /// Refused for <paramref name="why"/>. <paramref name="figure"/> is the port for <see cref="EgressRefusal.Port"/>, the open limit for
    /// <see cref="EgressRefusal.TooMany"/> and the seconds for <see cref="EgressRefusal.Unreachable"/> (1 to 65535), and 0 for every other
    /// code; anything else throws.
    /// </summary>
    public static EgressAnswer No(EgressRefusal why, int figure = 0)
    {
        EgressWire.CheckFigure(why, figure);
        return new(why, figure);
    }

    /// <summary>Null when the connection is allowed.</summary>
    public EgressRefusal? Refused { get; }

    /// <summary>The number the refusal's sentence names, or 0 (see <see cref="No"/>).</summary>
    public int Figure { get; }
}

/// <summary>
/// The egress wire between the sandbox service and the core, read and written only here so the two sides cannot differ.
/// <list type="bullet">
/// <item>The preamble, sandbox to core, one ASCII line of at most <see cref="MaxPreambleBytes"/> bytes:
/// <c>MESHSTEAD-EGRESS/1 &lt;token&gt; &lt;key&gt; &lt;CONNECT|HTTP&gt; &lt;host&gt; &lt;port&gt;\n</c>.</item>
/// <item>The answer, core to sandbox: <c>OK\n</c>, <c>NO &lt;code&gt;\n</c>, or <c>NO &lt;code&gt; &lt;figure&gt;\n</c> for the three codes
/// whose sentence names a number. Every answer is shorter than <see cref="MaxAnswerBytes"/>, the most a reader takes.</item>
/// </list>
/// Each field has one spelling; every other line is refused.
/// </summary>
public static class EgressWire
{
    public const string Version = "MESHSTEAD-EGRESS/1";
    public const int MaxPreambleBytes = 1024;
    public const int MaxAnswerBytes = 64;
    public const int MaxHostLength = 255;

    /// <summary>The shortest token either side reads or writes; a core or a sandbox set up with a shorter one frames and accepts nothing.</summary>
    public const int MinTokenLength = 32;

    /// <summary>
    /// The longest token either side is set up with (checked when each starts): so a preamble with the longest key and host still fits in
    /// <see cref="MaxPreambleBytes"/>.
    /// </summary>
    public const int MaxTokenLength = 256;

    private static readonly FrozenDictionary<string, EgressRefusal> Codes =
        Enum.GetValues<EgressRefusal>().ToFrozenDictionary(c => c.ToString(), StringComparer.Ordinal);

    /// <summary>
    /// The preamble line for <paramref name="preamble"/>, sent with <paramref name="token"/>, when <see cref="TryParsePreamble"/> reads that
    /// line back with that token as exactly <paramref name="preamble"/>; false, with nothing written, otherwise. The writer has no rule of
    /// its own, so it cannot frame a line the reader refuses: a key that is not a workspace key, a host of other characters than letters,
    /// digits and <c>. - _ : [ ]</c> or longer than <see cref="MaxHostLength"/>, a port outside 1 to 65535, a token shorter than
    /// <see cref="MinTokenLength"/> or with a character outside printable ASCII, or a line over <see cref="MaxPreambleBytes"/>.
    /// </summary>
    public static bool TryFormatPreamble(EgressPreamble preamble, string token, [NotNullWhen(true)] out byte[]? line)
    {
        ArgumentNullException.ThrowIfNull(preamble);
        line = null;
        if (KindText(preamble.Kind) is not { } kind) return false;
        var bytes = Encoding.ASCII.GetBytes($"{Version} {token} {preamble.Key} {kind} {preamble.Host} {preamble.Port}\n");
        if (!TryParsePreamble(bytes, token, out var back) || back != preamble) return false;
        line = bytes;
        return true;
    }

    /// <summary>
    /// The preamble in <paramref name="line"/> (its bytes up to and including the one <c>\n</c>), when it is exactly one this
    /// class writes and its token is <paramref name="token"/>, compared in fixed time. False for every other line, and for every line when
    /// <paramref name="token"/> is shorter than <see cref="MinTokenLength"/>: a core with no token, or a short one, accepts nothing.
    /// </summary>
    public static bool TryParsePreamble(ReadOnlySpan<byte> line, string token, [NotNullWhen(true)] out EgressPreamble? preamble)
    {
        preamble = null;
        if (!IsToken(token) || line.Length > MaxPreambleBytes || Text(line) is not { } text) return false;
        var parts = text.Split(' ');
        if (parts.Length != 6 || parts[0] != Version) return false;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(parts[1]), Encoding.ASCII.GetBytes(token))) return false;
        EgressKind? kind = parts[3] switch { "CONNECT" => EgressKind.Connect, "HTTP" => EgressKind.Http, _ => null };
        if (!WorkspaceKey.IsValid(parts[2]) || kind is null || !IsHost(parts[4]) || !TryNumber(parts[5], out var port)) return false;
        preamble = new(parts[2], kind.Value, parts[4], port);
        return true;
    }

    /// <summary>The answer line for <paramref name="answer"/>.</summary>
    public static byte[] FormatAnswer(EgressAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var text = answer.Refused switch
        {
            null => "OK\n",
            { } why when NeedsFigure(why) => $"NO {why} {answer.Figure}\n",
            { } why => $"NO {why}\n",
        };
        return Encoding.ASCII.GetBytes(text);
    }

    /// <summary>
    /// The answer in <paramref name="line"/> (its bytes up to and including the one <c>\n</c>), when it is exactly one
    /// <see cref="FormatAnswer"/> writes; false for every other line, which the sandbox treats as no answer.
    /// </summary>
    public static bool TryParseAnswer(ReadOnlySpan<byte> line, [NotNullWhen(true)] out EgressAnswer? answer)
    {
        answer = null;
        if (Text(line) is not { } text) return false;
        if (text == "OK")
        {
            answer = EgressAnswer.Ok;
            return true;
        }
        var parts = text.Split(' ');
        if (parts.Length is < 2 or > 3 || parts[0] != "NO" || !Codes.TryGetValue(parts[1], out var why)) return false;
        var figure = 0;
        if (NeedsFigure(why) != (parts.Length == 3) || (parts.Length == 3 && !TryNumber(parts[2], out figure))) return false;
        answer = EgressAnswer.No(why, figure);
        return true;
    }

    /// <summary>The sentence a person and a model read for <paramref name="why"/>; <paramref name="figure"/> as <see cref="EgressAnswer.No"/> takes it.</summary>
    public static string Says(EgressRefusal why, int figure = 0)
    {
        CheckFigure(why, figure);
        return why switch
        {
            EgressRefusal.Off => "workspace network is off; an admin can turn it on in Admin → Sandbox",
            EgressRefusal.NoCommand => "no command was running in this workspace",
            EgressRefusal.TooFast => "too many connection attempts; slow down",
            EgressRefusal.HttpNotOpen => "plain http is closed; use https",
            EgressRefusal.Port => $"port {figure} is closed",
            EgressRefusal.Local => "on the local network or a special address",
            EgressRefusal.IPv6 => "IPv6 addresses aren't reached; the name needs an IPv4 address",
            EgressRefusal.NoAddress => "the name has no address",
            EgressRefusal.CarriesKey => "the name carries something shaped like a key or token",
            EgressRefusal.TooMany => $"{figure} connections were already open in this workspace",
            EgressRefusal.BadRequest => "the proxy request couldn't be read",
            EgressRefusal.Unreachable => $"it could not be reached within {figure} seconds",
            EgressRefusal.GitUnavailable => "git credentials are unavailable; reconnect in Settings > Connections",
            EgressRefusal.GitAmbiguous => "another command makes the git credential ambiguous; try again when it ends",
            EgressRefusal.GitRefused => "the request is not an allowlisted Git smart-HTTP operation",
            EgressRefusal.ApiRefused => "the request is not one the signed route takes",
            EgressRefusal.NotAllowed => "host is not on the org's workspace network allow-list; an admin can allow it in Admin → Sandbox",
            EgressRefusal.UnattendedGuard => "blocked by the unattended code-ship guard (protected branch push, PR merge, release, or restricted repo write)",
            EgressRefusal.SecretHostMismatch => "a host-bound secret cannot be sent to this host",
            EgressRefusal.SecretRefreshFailed => "the connected account token expired and could not be refreshed; reconnect it in Settings → Integrations",
            EgressRefusal.SecretLocationNotAllowed => "a host-bound secret can only be sent in request headers unless URL or body substitution is enabled for it",
            _ => throw new ArgumentOutOfRangeException(nameof(why), why, null),
        };
    }

    internal static void CheckFigure(EgressRefusal why, int figure)
    {
        if (!Enum.IsDefined(why)) throw new ArgumentOutOfRangeException(nameof(why), why, null);
        if (NeedsFigure(why) ? figure is < 1 or > 65535 : figure != 0)
            throw new ArgumentOutOfRangeException(nameof(figure), figure, $"{why} takes {(NeedsFigure(why) ? "a figure from 1 to 65535" : "no figure")}.");
    }

    private static bool NeedsFigure(EgressRefusal why) => why is EgressRefusal.Port or EgressRefusal.TooMany or EgressRefusal.Unreachable;

    private static string? KindText(EgressKind kind) => kind switch { EgressKind.Connect => "CONNECT", EgressKind.Http => "HTTP", _ => null };

    /// <summary>
    /// The line without its last byte, when that is <c>\n</c> and no byte is over 0x7E; null otherwise. ASCII decoding would read such a
    /// byte as <c>?</c>, which a token may hold. Every other byte outside a field's few characters is refused by that field's rule.
    /// </summary>
    private static string? Text(ReadOnlySpan<byte> line)
    {
        if (line.IsEmpty || line[^1] != (byte)'\n') return null;
        var body = line[..^1];
        foreach (var b in body)
            if (b > 0x7E) return null;
        return Encoding.ASCII.GetString(body);
    }

    private static bool IsToken(string? token) => token is { Length: >= MinTokenLength } && token.All(c => c is > ' ' and <= '~');

    private static bool IsHost(string? host) =>
        host is { Length: > 0 and <= MaxHostLength } && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '[' or ']');

    /// <summary>A number from 1 to 65535 in its one spelling: digits only, no sign, no leading zero.</summary>
    private static bool TryNumber(string text, out int value)
    {
        value = 0;
        if (text.Length is < 1 or > 5 || text[0] == '0' || !text.All(char.IsAsciiDigit)) return false;
        value = int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        return value <= 65535;
    }
}
