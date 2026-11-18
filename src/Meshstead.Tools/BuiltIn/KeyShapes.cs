using System.Text.RegularExpressions;
using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>
/// Whether a web address carries a key: something shaped like one, or one of the secrets this install holds, as it is
/// or encoded. Every form of the address is checked (<see cref="Forms"/>), so %-encoding it, even twice, hides nothing.
/// Nothing here says what it found, or where: a caller can only say that it found something. And the masking of a tool's
/// result (<see cref="Mask"/>): what is shaped like a key, a credential header's value, a private key, a password in an
/// address or a connection string, is replaced with <see cref="SecretForms.Removed"/>, and the rest is kept.
/// </summary>
public static partial class KeyShapes
{
    /// <summary>
    /// The shortest secret looked for exactly; a shorter one would match ordinary text. The same floor as the agent
    /// module's <c>ProviderErrors.MinScrubbedLength</c>, and the one <see cref="SecretForms"/> scrubs stored arguments by.
    /// </summary>
    public const int MinSecretLength = SecretForms.MinLength;

    private const int MaxDecodes = 3;

    /// <summary>
    /// The address as given; its <see cref="Uri.AbsoluteUri"/> when it parses; and each of those %-decoded again and
    /// again until it stops changing, at most three times. No form appears twice.
    /// </summary>
    public static IReadOnlyList<string> Forms(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var forms = new List<string>();
        Add(forms, url);
        if (Uri.TryCreate(url, UriKind.Absolute, out var parsed)) Add(forms, parsed.AbsoluteUri);
        foreach (var start in forms.ToList())
        {
            var current = start;
            for (var i = 0; i < MaxDecodes; i++)
            {
                var decoded = Uri.UnescapeDataString(current);
                if (decoded == current) break;
                Add(forms, decoded);
                current = decoded;
            }
        }
        return forms;
    }

    /// <summary>True when <paramref name="text"/> holds anything shaped like a well-known kind of key or token.</summary>
    public static bool LooksLikeAKey(string text) => Shapes().IsMatch(text);

    /// <summary>
    /// True when any form of <paramref name="url"/> holds something shaped like a key, or any of
    /// <paramref name="secrets"/> of <see cref="MinSecretLength"/> characters or more: as it is, as lower-case hex of
    /// its UTF-8 bytes, or in base64 or base64url at any of the three byte alignments (so it is found inside a longer
    /// encoded string too). The encodings are <see cref="SecretForms.Encodings"/>, which the agent module also scrubs a call's
    /// arguments of before it is sent; so an address holding <see cref="SecretForms.Removed"/> (or
    /// <see cref="SecretForms.Unchecked"/>) counts as carrying a key, and is refused as one.
    /// </summary>
    public static bool Carries(string url, IEnumerable<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var forms = Forms(url);
        if (forms.Any(LooksLikeAKey)) return true;
        // Where the agent module took a held key out (SecretForms.Scrub), the call is sent with its marker: that is a key too.
        if (forms.Any(f => f.Contains(SecretForms.Removed, StringComparison.Ordinal) || f.Contains(SecretForms.Unchecked, StringComparison.Ordinal)))
            return true;

        foreach (var secret in secrets)
        {
            if (secret is not { Length: >= MinSecretLength }) continue;
            var encodings = SecretForms.Encodings(secret);
            foreach (var form in forms)
            {
                if (form.Contains(secret, StringComparison.Ordinal)) return true;
                foreach (var (encoded, comparison) in encodings)
                    if (form.Contains(encoded, comparison)) return true;
            }
        }
        return false;
    }

    private static void Add(List<string> forms, string form)
    {
        if (!forms.Contains(form, StringComparer.Ordinal)) forms.Add(form);
    }

    // Only "sk-" must start a word: inside one ("mask-your-data-...", "task-...", "risk-...") it is ordinary text. Every
    // other prefix counts wherever it appears, so a character glued in front ("xAKIA...") hides nothing.
    [GeneratedRegex("""
        (?:
            (?<![A-Za-z0-9])sk-[A-Za-z0-9_-]{20,}
          | gh[pousr]_[A-Za-z0-9]{36,}
          | github_pat_[A-Za-z0-9_]{22,}
          | xox[abprs]-[A-Za-z0-9-]{10,}
          | AKIA[0-9A-Z]{16}
          | AIza[0-9A-Za-z_-]{35}
          | glpat-[A-Za-z0-9_-]{20,}
          | hf_[A-Za-z0-9]{30,}
          | eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.
        )
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Shapes();

    /// <summary>
    /// <paramref name="text"/>, a tool's result, with what is shaped like a key masked: each replaced with
    /// <see cref="SecretForms.Removed"/>, and everything else kept as it is. <paramref name="masked"/> is how many were: a count to
    /// log, never what they were. Masked are a key of a well-known kind (every shape <see cref="LooksLikeAKey"/> knows, and Stripe,
    /// Slack app, npm and age keys besides), a private key's block (PEM, PGP, PuTTY, or a PEM key in base64), the value of an
    /// <c>Authorization</c>, <c>Cookie</c> or API-key header, the password in an address's user-info or a connection string, and
    /// the value of a query parameter that names a key, a token, a password or a signature. Each is anchored on a prefix or a
    /// name and a length, so a hash, a commit id, a UUID, base64 text or a long id is left alone; nothing is guessed from how random
    /// a string looks. The text is hostile and may be large: every shape is matched without backtracking, in time linear in its
    /// length; the caller decides how much of it is worth scanning.
    /// </summary>
    public static string Mask(string text, out int masked)
    {
        ArgumentNullException.ThrowIfNull(text);
        var count = 0;
        foreach (var shape in MaskShapes)
            text = shape.Replace(text, m =>
            {
                // A base64 blob that opens like "-----BEGIN" is a private key only when it says so; a certificate is left alone.
                if (m.Groups["pem"].Success && !IsPrivateKey(m.Groups["pem"].Value)) return m.Value;
                var v = m.Groups["v"];
                // A value an earlier mask already took out ("Password=[removed: a key]") is not masked again.
                if (v.Success && v.ValueSpan.StartsWith(Marker, StringComparison.Ordinal)) return m.Value;
                count++;
                if (!v.Success) return SecretForms.Removed;
                var at = v.Index - m.Index;
                return string.Concat(m.Value.AsSpan(0, at), SecretForms.Removed, m.Value.AsSpan(at + v.Length));
            });
        masked = count;
        return text;
    }

    // The masks. Where a group "v" matched, only it is replaced: the header's name, the address, the parameter's name stay. Several
    // regexes, each run over the text as the one before left it, so a match of one (a connection string's line) never hides another
    // shape inside it. None looks behind or ahead: a boundary is matched as a character, and NonBacktracking keeps each linear.

    /// <summary>Keys of a well-known kind: a prefix, and a body of a known alphabet and length. Case matters: AKIA is upper-case.</summary>
    private const string KeyTokens =
        // Only "sk-" must start a word: inside one ("task-", "mask-your-data-…") it is ordinary text.
        "(?:^|[^A-Za-z0-9])(?<v>sk-[A-Za-z0-9_-]{20,})"
        + "|(?<v>gh[pousr]_[A-Za-z0-9]{36,})"
        + "|(?<v>github_pat_[A-Za-z0-9_]{22,})"
        + "|(?<v>xox[abprs]-[A-Za-z0-9-]{10,})"
        + "|(?<v>xapp-[0-9]+-[A-Za-z0-9-]{10,})"
        + "|(?<v>AKIA[0-9A-Z]{16})"
        + "|(?<v>AIza[0-9A-Za-z_-]{35})"
        + "|(?<v>glpat-[A-Za-z0-9_-]{20,})"
        + "|(?<v>hf_[A-Za-z0-9]{30,})"
        // Stripe's secret and restricted keys, live and test.
        + "|(?<v>[rs]k_(?:live|test)_[A-Za-z0-9]{16,})"
        + "|(?<v>npm_[A-Za-z0-9]{36})"
        + "|(?<v>AGE-SECRET-KEY-1[0-9A-Z]{20,})"
        // A JWT (a long-lived access token often is one): two base64url parts that open "{", and its signature.
        + "|(?<v>eyJ[A-Za-z0-9_-]{10,}\\.eyJ[A-Za-z0-9_-]{10,}\\.[A-Za-z0-9_-]*)";

    /// <summary>
    /// A private key's block: PEM or PGP from its BEGIN line to its END line, or, cut off before its END, through the base64 that
    /// follows; a PuTTY key's private lines; a PEM key encoded in base64 (a kubeconfig's <c>client-key-data</c>).
    /// </summary>
    private const string KeyBlocks =
        "-----BEGIN[A-Z ]{0,40}PRIVATE KEY(?:[ ]BLOCK)?-----(?:[\\s\\S]*?-----END[A-Z ]{0,40}PRIVATE KEY(?:[ ]BLOCK)?-----|[A-Za-z0-9+/=\\s:,.-]*)"
        + "|Private-Lines:[ \\t]*[0-9]+[ \\t]*\\r?\\n(?<v>(?:[ \\t]*[A-Za-z0-9+/=]{16,}[ \\t]*\\r?\\n?)+)"
        + "|(?<pem>LS0tLS1CRUdJTi[A-Za-z0-9+/=]{60,})";

    /// <summary>How <see cref="SecretForms.Removed"/> (and <see cref="SecretForms.Unchecked"/>) start.</summary>
    private const string Marker = "[removed:";

    private const string ApiKeyHeaders = "(?:x-api-key|x-goog-api-key|api-key|apikey|x-api-token|x-auth-token|x-access-token)";
    private const string Credential = "(?<v>[a-z0-9._~+/=-]{8,})";

    /// <summary>
    /// An authorization's value: after a scheme word (kept), eight characters or more; with none, sixteen or more, so a word in prose
    /// ("authorization: pending") is not one.
    /// </summary>
    private const string Authorization =
        "(?:(?:bearer|basic|token|digest|negotiate|ntlm|bot|apikey|jwt|oauth|sso-key|ssws)[ \\t]+" + Credential + "|(?<v>[a-z0-9._~+/=-]{16,}))";

    /// <summary>
    /// A credential header's value, in a header line, a curl argument or a log (<c>Authorization: Bearer …</c>), or as a quoted name and a
    /// quoted value (<c>"Authorization": "Bearer …"</c>). A quoted name followed by code (<c>{"x-api-key": key}</c>) is not a value.
    /// Names are matched ignoring case.
    /// </summary>
    private const string CredentialHeaders =
        "[\"'](?:proxy-)?authorization[\"'][ \\t]*:[ \\t]*[\"']" + Authorization
        + "|(?:proxy-)?authorization[ \\t]*:[ \\t]*[\"']?" + Authorization
        + "|[\"']" + ApiKeyHeaders + "[\"'][ \\t]*:[ \\t]*[\"']" + Credential
        + "|" + ApiKeyHeaders + "[ \\t]*:[ \\t]*[\"']?" + Credential
        + "|[\"'](?:set-)?cookie[\"'][ \\t]*:[ \\t]*[\"'](?<v>[^\"'\\r\\n]+)"
        + "|(?:set-)?cookie[ \\t]*:[ \\t]*(?<v>[a-z0-9!#$%&*+.^_|~-]+=[^\\r\\n\"']*)";

    /// <summary>The password of an address's user-info (<c>postgres://app:…@db</c>), or a bare token there (<c>https://…@github.com</c>).</summary>
    private const string UserInfo =
        "[A-Za-z][A-Za-z0-9+.-]*://(?:[^\\s/?#@:\"'<>]*:(?<v>[^\\s/?#@\"'<>]+)|(?<v>[A-Za-z0-9._~%+-]{16,}))@";

    /// <summary>The value of a query or fragment parameter whose name says it is a credential. Names are matched ignoring case.</summary>
    private const string QueryCredentials =
        "[?&;#](?:access_token|refresh_token|id_token|token|api_key|apikey|client_secret|password|auth|jwt|session|secret|key|code"
        + "|signature|x-amz-signature|x-goog-signature|sig)=(?<v>[^&#;\\s\"'<>\\[\\]]{8,})";

    private const string ConnectionKeys =
        "(?:server|host|data[ ]source|address|addr|user[ ]?id|uid|user|username|database|dbname|initial[ ]catalog|port)";

    /// <summary>
    /// A connection string's password (<c>Host=db;Password=…</c>, libpq's <c>host=db password=…</c>): only on a line that also names a
    /// host, a user, a database or a port, before or after it. Names are matched ignoring case.
    /// </summary>
    private const string ConnectionStrings =
        "(?:^|[\\s;\"'])" + ConnectionKeys + "[ \\t]*=[^\\r\\n]*?[\\s;\"'](?:password|pwd)[ \\t]*=[ \\t]*(?<v>[^;\\s\"'&]+)"
        + "|(?:^|[\\s;\"'])(?:password|pwd)[ \\t]*=[ \\t]*(?<v>[^;\\s\"'&]+)[^\\r\\n]*?[\\s;\"']" + ConnectionKeys + "[ \\t]*=";

    private const RegexOptions Masking = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private static readonly Regex[] MaskShapes =
    [
        new(KeyBlocks, Masking),
        new(KeyTokens, Masking),
        new(CredentialHeaders, Masking | RegexOptions.IgnoreCase),
        new(UserInfo, Masking),
        // Before the query mask, which would take only the part of "Password=…" its alphabet allows.
        new(ConnectionStrings, Masking | RegexOptions.IgnoreCase),
        new(QueryCredentials, Masking | RegexOptions.IgnoreCase),
    ];

    /// <summary>Whether a base64 blob that opens as "-----BEGIN" decodes to a private key's header.</summary>
    private static bool IsPrivateKey(string base64)
    {
        var head = base64[..(Math.Min(base64.Length, 88) / 4 * 4)];
        try
        {
            return System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(head)).Contains("PRIVATE KEY", StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
