using System.Text.RegularExpressions;

namespace Meshstead.Secrets;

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
          | msn_[A-Za-z0-9_-]{32,}
          | msk_[A-Za-z0-9_-]{20,}
          | eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.
        )
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Shapes();

    /// <summary>
    /// <paramref name="text"/>, a tool's result, with what is shaped like a key masked: each replaced with
    /// <see cref="SecretForms.Removed"/>, and everything else kept as it is. <paramref name="masked"/> is how many were: a count to
    /// log, never what they were.
    /// </summary>
    public static string Mask(string text, out int masked)
    {
        ArgumentNullException.ThrowIfNull(text);
        var count = 0;
        foreach (var shape in MaskShapes)
        {
            var m = shape.Match(text);
            if (!m.Success) continue;
            var built = new System.Text.StringBuilder(text.Length);
            var last = 0;
            for (; m.Success; m = m.NextMatch())
            {
                // A base64 blob that opens like "-----BEGIN" is a private key only when it says so; a certificate is left alone.
                if (m.Groups["pem"].Success && !IsPrivateKey(m.Groups["pem"].Value)) continue;
                var v = Value(m);
                if (v is not null && Spared(v, text)) continue;
                count++;
                var (from, length) = v is null ? (m.Index, m.Length) : (v.Index, v.Length);
                built.Append(text, last, from - last).Append(SecretForms.Removed);
                last = from + length;
            }
            built.Append(text, last, text.Length - last);
            text = built.ToString();
        }
        masked = count;
        return text;
    }

    private static Group? Value(Match m)
    {
        foreach (var name in ValueGroups)
            if (m.Groups[name] is { Success: true } g) return g;
        return null;
    }

    private static readonly string[] ValueGroups = ["v", "cred", "bare", "field", "env"];

    private static bool Spared(Group value, string text)
    {
        var v = value.ValueSpan;
        if (v.StartsWith(Marker, StringComparison.Ordinal)) return true;
        if (Bracketed(v)) return true;
        if (value.Name == "v") return false;
        if (!v.ContainsAnyExcept(PlaceholderUpper) || !v.ContainsAnyExcept(PlaceholderFill) || !v.ContainsAnyExceptInRange('0', '9')) return true;
        if (value.Name == "bare") return !Opaque(v);
        var end = value.Index + value.Length;
        var next = end < text.Length ? text[end] : '\0';
        if (v.Contains("://", StringComparison.Ordinal) || next is '(' or '[') return true;
        var word = v.Length <= 12 && !v.ContainsAnyExceptInRange('a', 'z');
        return value.Name switch
        {
            "cred" => word || Phrase(v),
            "field" => word || Phrase(v) || Reference(v, text, end) || Path(v) || (v[0] is '-' or '?' or '=' && value.Index > 0 && text[value.Index - 1] == ':'),
            "env" => word || Phrase(v) || Path(v),
            _ => false,
        };
    }

    private static readonly System.Buffers.SearchValues<char> PhraseChars = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyz_-");

    private static bool Phrase(ReadOnlySpan<char> v)
    {
        if (v.Length == 0 || !char.IsAsciiLetterLower(v[0]) || v.ContainsAnyExcept(PhraseChars)) return false;
        var groups = 0;
        var length = -1;
        var same = true;
        var start = 0;
        for (var i = 0; i <= v.Length; i++)
        {
            if (i < v.Length && v[i] is not ('_' or '-')) continue;
            var size = i - start;
            start = i + 1;
            if (size == 0) continue;
            groups++;
            if (length >= 0 && size != length) same = false;
            length = size;
        }
        return groups >= 2 && !(groups >= 3 && same);
    }

    private static bool Reference(ReadOnlySpan<char> v, string text, int end)
    {
        if (v.Length > 0 && v[^1] is '!' or '?') v = v[..^1];
        if (v.Length == 0 || v[0] == '.' || v[^1] == '.' || v.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var c in v)
            if (!(char.IsAsciiLetter(c) || c is '_' or '.')) return false;
        if (!(char.IsAsciiLetter(v[0]) || v[0] == '_')) return false;
        if (v.Contains('.')) return true;
        if (!v.ContainsAnyInRange('A', 'Z')) return false;
        if (char.IsAsciiLetterLower(v[0])) return true;
        var at = end;
        while (at < text.Length && text[at] is ' ' or '\t') at++;
        return at < text.Length && text[at] is ';' or ',' or ')' or '=';
    }

    private static bool Path(ReadOnlySpan<char> v) => v.StartsWith("/") || v.StartsWith("~/") || v.StartsWith("./") || v.StartsWith("../");

    private static bool Bracketed(ReadOnlySpan<char> v) =>
        v.Length >= 2 && ((v[0] == '{' || (v[0] == '$' && v.Length > 2 && v[1] == '{')) && v[^1] == '}' || v[0] == '<' && v[^1] == '>' || v[0] == '%' && v[^1] == '%');

    private static readonly System.Buffers.SearchValues<char> PlaceholderUpper = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ_");
    private static readonly System.Buffers.SearchValues<char> PlaceholderFill = System.Buffers.SearchValues.Create("xX*.#-<>");

    private static bool Opaque(ReadOnlySpan<char> value)
    {
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i < value.Length && char.IsAsciiLetterOrDigit(value[i])) continue;
            var run = value[start..i];
            if (run.Length >= 16 && run.ContainsAnyExceptInRange('a', 'z') && run.ContainsAnyExceptInRange('A', 'Z') && run.ContainsAnyExceptInRange('0', '9'))
                return true;
            start = i + 1;
        }
        return false;
    }

    private const string KeyTokens =
        "(?:^|[^A-Za-z0-9])(?<bare>sk-[A-Za-z0-9_-]{20,})"
        + "|(?<v>gh[pousr]_[A-Za-z0-9]{36,})"
        + "|(?<v>github_pat_[A-Za-z0-9_]{22,})"
        + "|(?<v>xox[abprs]-[A-Za-z0-9-]{10,})"
        + "|(?<v>xapp-[0-9]+-[A-Za-z0-9-]{10,})"
        + "|(?<v>A(?:KIA|SIA)[0-9A-Z]{16})"
        + "|(?<v>AIza[0-9A-Za-z_-]{35})"
        + "|(?<v>ya29\\.[0-9A-Za-z_-]{20,})"
        + "|(?<v>glpat-[A-Za-z0-9_-]{20,})"
        + "|(?<v>hf_[A-Za-z0-9]{30,})"
        + "|(?<v>msn_[A-Za-z0-9_-]{32,})"
        + "|(?<v>msk_[A-Za-z0-9_-]{20,})"
        + "|(?<v>[rs]k_(?:live|test)_[A-Za-z0-9]{16,})"
        + "|(?<v>npm_[A-Za-z0-9]{36})"
        + "|(?<v>AGE-SECRET-KEY-1[0-9A-Z]{20,})"
        + "|(?:^|[^0-9])(?<v>[0-9]{8,10}:AA[A-Za-z0-9_-]{30,})"
        + "|(?<v>eyJ[A-Za-z0-9_-]{10,}\\.eyJ[A-Za-z0-9_-]{10,}\\.[A-Za-z0-9_-]*)";

    private const string KeyBlocks =
        "-----BEGIN[A-Z ]{0,40}PRIVATE KEY(?:[ ]BLOCK)?-----(?:[\\s\\S]*?-----END[A-Z ]{0,40}PRIVATE KEY(?:[ ]BLOCK)?-----|[A-Za-z0-9+/=\\s:,.-]*)"
        + "|----[ ]BEGIN[ ]SSH2[ ](?:ENCRYPTED[ ])?PRIVATE[ ]KEY[ ]----(?:[\\s\\S]*?----[ ]END[ ]SSH2[ ](?:ENCRYPTED[ ])?PRIVATE[ ]KEY[ ]----|[A-Za-z0-9+/=\\s:,.\"-]*)"
        + "|Private-Lines:[ \\t]*[0-9]+[ \\t]*\\r?\\n(?<v>(?:[ \\t]*[A-Za-z0-9+/=]{16,}[ \\t]*\\r?\\n?)+)"
        + "|(?<pem>LS0tLS1CRUdJTi[A-Za-z0-9+/=]{60,})";

    private const string Marker = "[removed:";
    private const string Quote = "\\\\?[\"']";
    private const string ApiKeyHeaders = "(?:x-api-key|x-goog-api-key|api-key|apikey|x-api-token|x-auth-token|x-access-token)";
    private const string Credential = "(?<cred>[a-z0-9._~+/=-]{8,})";

    private const string Authorization =
        "(?:(?:bearer|basic|token|digest|negotiate|ntlm|bot|apikey|jwt|oauth|sso-key|ssws)[ \\t]+" + Credential + "|(?<bare>[a-z0-9._~+/=-]{16,}))";

    private const string CredentialHeaders =
        Quote + "(?:proxy-)?authorization" + Quote + "[ \\t]*:[ \\t]*" + Quote + Authorization
        + "|(?:proxy-)?authorization[ \\t]*:[ \\t]*[\"']?" + Authorization
        + "|" + Quote + ApiKeyHeaders + Quote + "[ \\t]*:[ \\t]*" + Quote + Credential
        + "|" + ApiKeyHeaders + "[ \\t]*:[ \\t]*[\"']?" + Credential
        + "|" + Quote + "(?:set-)?cookie" + Quote + "[ \\t]*:[ \\t]*" + Quote + "(?<v>[^\"'\\\\\\r\\n]+)"
        + "|(?:set-)?cookie[ \\t]*:[ \\t]*(?<v>[a-z0-9!#$%&*+.^_|~-]+=[^\\r\\n\"']*)";

    private const string FieldNames =
        "(?:access_token|refresh_token|id_token|client_secret|api_key|apikey|secret|secret_key|password|passwd|private_key|auth|auth_token"
        + "|token|aws_secret_access_key|aws_session_token)";

    private const string NamePrefix = "(?:[a-z0-9]+[._-])*";

    private const string FieldCredentials =
        Quote + NamePrefix + FieldNames + Quote + "[ \\t]*[:=][ \\t]*" + Quote + "(?<cred>[^\"'\\\\\\s<$\\[{][^\"'\\\\\\s]{7,})"
        + "|(?:^|[\\s{,;(])" + NamePrefix + FieldNames + "[ \\t]*[:=][ \\t]*[\"']?(?<field>[^\\s\"'$<{\\[(),;][^\\s\"',;()\\[}]{7,})";

    private const string EnvAssignments =
        "(?:^|[\\s;&|'\"])(?:export[ \\t]+)?[A-Z0-9_]*(?:SECRET|TOKEN|PASSWORD|PASSWD|API_KEY|APIKEY|ACCESS_KEY|PRIVATE_KEY|SECRET_KEY|CREDENTIALS?)"
        + "(?:_BASE)?=[\"']?(?<env>[^\\s\"'$<{\\[(][^\\s\"']{7,})";

    private const string UserInfo =
        "[A-Za-z][A-Za-z0-9+.-]*://(?:[^\\s/?#@:\"'<>]*:(?<cred>[^\\s/?#@\"'<>]+)|(?<v>[A-Za-z0-9._~%+-]{16,}))@";

    private const string QueryValue = "[^&#;\\s\"'<>\\[\\]]";

    private const string QueryCredentials =
        "[?&;#](?:password|passwd|pwd)=(?<cred>" + QueryValue + "+)"
        + "|[?&;#]code=(?<v>" + QueryValue + "{16,})"
        + "|[?&;#](?:access_token|refresh_token|id_token|token|api_key|apikey|client_secret|auth|jwt|secret|key|signature|x-amz-signature"
        + "|x-amz-security-token|x-goog-signature|sig)=(?<cred>" + QueryValue + "{8,})";

    private const string ConnectionKeys =
        "(?:server|host|data[ ]source|address|addr|user[ ]?id|uid|user|username|database|dbname|initial[ ]catalog|port)";

    private const string ConnectionPassword =
        "(?:password|pwd)[ \\t]*=[ \\t]*(?:\"(?<cred>[^\"\\r\\n]+)\"|'(?<cred>[^'\\r\\n]+)'|(?<cred>[^;\\s\"'&]+))";

    private const string ConnectionStrings =
        "(?:^|[\\s;\"'])" + ConnectionKeys + "[ \\t]*=[^\\r\\n]*?[\\s;\"']" + ConnectionPassword
        + "|(?:^|[\\s;\"'])" + ConnectionPassword + "[^\\r\\n]*?[\\s;\"']" + ConnectionKeys + "[ \\t]*="
        + "|(?:^|[\\s;\"'])(?:AccountKey|SharedAccessKey)[ \\t]*=[ \\t]*(?<v>[A-Za-z0-9+/]{20,}={0,2})";

    private const RegexOptions Masking = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private static readonly Regex[] MaskShapes =
    [
        new(KeyBlocks, Masking),
        new(KeyTokens, Masking),
        new(CredentialHeaders, Masking | RegexOptions.IgnoreCase),
        new(FieldCredentials, Masking | RegexOptions.IgnoreCase),
        new(EnvAssignments, Masking),
        new(UserInfo, Masking),
        new(ConnectionStrings, Masking | RegexOptions.IgnoreCase),
        new(QueryCredentials, Masking | RegexOptions.IgnoreCase),
    ];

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
