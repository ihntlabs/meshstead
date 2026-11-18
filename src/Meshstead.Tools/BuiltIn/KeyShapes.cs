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
    /// Slack app, npm, age, AWS temporary, Google OAuth and Telegram bot keys besides), a private key's block (PEM, PGP, SSH2, PuTTY, or
    /// a PEM key in base64), the value of an <c>Authorization</c>, <c>Cookie</c> or API-key header, the value of a credential field
    /// (<c>"access_token": …</c>, <c>aws_secret_access_key = …</c>, <c>password: …</c>), of an UPPER_SNAKE environment variable
    /// whose name says secret, token, password, API key, access key, private key or credential, the password in an address's
    /// user-info or a connection string, an Azure account key, and the value of a query parameter that names a credential. Each is
    /// anchored on a prefix or a name and a length, so a hash, a commit id, a UUID, base64 text or a long id is left alone; nothing is
    /// guessed from how random a string looks. A value is left alone when it is already a marker, a placeholder (YOUR_API_KEY,
    /// xxxxxxxx, all digits), and, for the looser rules, when it is a plain word, an address, or code (<c>os.environ[…]</c>). The text
    /// is hostile and may be large: every shape is matched without backtracking, in time linear in its length; the caller decides how
    /// much of it is worth scanning.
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

    // The masks. Where a value group matched, only it is replaced: the header's name, the address, the parameter's name stay. Three kinds
    // of value: "v" is masked as it is; "cred" (a looser rule's value) is spared when it is a placeholder, a number, a plain word, an
    // address or code; "bare" (a value with no prefix or scheme to anchor it) is masked only when it is opaque. Several regexes, each run
    // over the text as the one before left it, so a match of one (a connection string's line) never hides another shape inside it. None
    // looks behind or ahead: a boundary is matched as a character, and NonBacktracking keeps each linear.

    private static Group? Value(Match m)
    {
        foreach (var name in ValueGroups)
            if (m.Groups[name] is { Success: true } g) return g;
        return null;
    }

    private static readonly string[] ValueGroups = ["v", "cred", "bare", "field", "env"];

    /// <summary>
    /// Whether a matched value of <paramref name="text"/> is left alone. Every kind: a value an earlier mask took out, and a bracketed
    /// placeholder (<c>{your_password}</c>, <c>&lt;token&gt;</c>, <c>%VAR%</c>). Every kind but "v": a placeholder (YOUR_API_KEY,
    /// ********), a number, an address, code (a following <c>(</c> or <c>[</c>). Then by kind: "bare" unless opaque; "cred" a plain
    /// lower-case word or phrase (<c>app</c>, <c>dev-only-secret-change-me</c>); "field" (an unquoted field, often code or config) a lower-case word or phrase, an identifier or a dotted reference
    /// with no digit (<c>cancellationToken</c>, <c>response.data.token</c>, <c>process.env.JWT_SECRET!</c>), or a path; "env" a
    /// lower-case word of up to twelve letters, a lower-case phrase (<c>replace_me_in_prod</c>), or a path.
    /// </summary>
    private static bool Spared(Group value, string text)
    {
        var v = value.ValueSpan;
        // A value an earlier mask already took out ("Password=[removed: a key]") is not masked again.
        if (v.StartsWith(Marker, StringComparison.Ordinal)) return true;
        if (Bracketed(v)) return true;
        if (value.Name == "v") return false;
        // A placeholder (YOUR_API_KEY, REDACTED, xxxxxxxx, ********) or a number.
        if (!v.ContainsAnyExcept(PlaceholderUpper) || !v.ContainsAnyExcept(PlaceholderFill) || !v.ContainsAnyExceptInRange('0', '9')) return true;
        if (value.Name == "bare") return !Opaque(v);
        var end = value.Index + value.Length;
        var next = end < text.Length ? text[end] : '\0';
        if (v.Contains("://", StringComparison.Ordinal) || next is '(' or '[') return true;
        // A plain lower-case word of up to twelve letters (app, postgres, wordpress, mailhog); a longer one may be a password.
        var word = v.Length <= 12 && !v.ContainsAnyExceptInRange('a', 'z');
        return value.Name switch
        {
            "cred" => word || Phrase(v),
            // A shell default (${NAME:-changeme}) is a dev default, not a value.
            "field" => word || Phrase(v) || Reference(v, text, end) || Path(v) || (v[0] is '-' or '?' or '=' && value.Index > 0 && text[value.Index - 1] == ':'),
            "env" => word || Phrase(v) || Path(v),
            _ => false,
        };
    }

    private static readonly System.Buffers.SearchValues<char> PhraseChars = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyz_-");

    /// <summary>
    /// Lower-case letters in two or more groups with <c>_</c> or <c>-</c> between them: a placeholder phrase (<c>your-secret-key-here</c>);
    /// a lone word is not one (see the twelve-letter rule). Not three or more
    /// groups of one length: that is how app passwords are written (<c>abcd-efgh-ijkl-mnop</c>).
    /// </summary>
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

    /// <summary>
    /// Code, not a value: a dotted reference with no digit (<c>response.data.token</c>, <c>process.env.JWT_SECRET!</c>), or an identifier
    /// with an upper-case letter that is camelCase (<c>cancellationToken</c>) or is followed by code punctuation (<c>AccessToken;</c>,
    /// <c>SecretStr)</c>, <c>AuthBackend =</c>). A capitalised word at a line's end (<c>password: SuperSecretPassword</c>) is a value.
    /// </summary>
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

    /// <summary>A placeholder in brackets: <c>{…}</c>, <c>${…}</c>, <c>&lt;…&gt;</c>, <c>%…%</c>.</summary>
    private static bool Bracketed(ReadOnlySpan<char> v) =>
        v.Length >= 2 && ((v[0] == '{' || (v[0] == '$' && v.Length > 2 && v[1] == '{')) && v[^1] == '}' || v[0] == '<' && v[^1] == '>' || v[0] == '%' && v[^1] == '%');

    private static readonly System.Buffers.SearchValues<char> PlaceholderUpper = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ_");
    private static readonly System.Buffers.SearchValues<char> PlaceholderFill = System.Buffers.SearchValues.Create("xX*.#-<>");

    /// <summary>
    /// Whether a value looks made by a machine: it holds a run of sixteen letters and digits that is not all one case of letters, nor
    /// all digits. A slug (<c>sk-SK-podpora-nastavenie</c>) or a phrase (<c>required-for-all-endpoints</c>) has none; a key has one.
    /// </summary>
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

    /// <summary>Keys of a well-known kind: a prefix, and a body of a known alphabet and length. Case matters: AKIA is upper-case.</summary>
    private const string KeyTokens =
        // Only "sk-" must start a word: inside one ("task-", "mask-your-data-…") it is ordinary text; and its body must be opaque.
        "(?:^|[^A-Za-z0-9])(?<bare>sk-[A-Za-z0-9_-]{20,})"
        + "|(?<v>gh[pousr]_[A-Za-z0-9]{36,})"
        + "|(?<v>github_pat_[A-Za-z0-9_]{22,})"
        + "|(?<v>xox[abprs]-[A-Za-z0-9-]{10,})"
        + "|(?<v>xapp-[0-9]+-[A-Za-z0-9-]{10,})"
        // AWS: a long-lived access key id, and a temporary one.
        + "|(?<v>A(?:KIA|SIA)[0-9A-Z]{16})"
        + "|(?<v>AIza[0-9A-Za-z_-]{35})"
        // Google's OAuth access token.
        + "|(?<v>ya29\\.[0-9A-Za-z_-]{20,})"
        + "|(?<v>glpat-[A-Za-z0-9_-]{20,})"
        + "|(?<v>hf_[A-Za-z0-9]{30,})"
        // Stripe's secret and restricted keys, live and test.
        + "|(?<v>[rs]k_(?:live|test)_[A-Za-z0-9]{16,})"
        + "|(?<v>npm_[A-Za-z0-9]{36})"
        + "|(?<v>AGE-SECRET-KEY-1[0-9A-Z]{20,})"
        // A Telegram bot's token: its id, a colon, and "AA" with the rest.
        + "|(?:^|[^0-9])(?<v>[0-9]{8,10}:AA[A-Za-z0-9_-]{30,})"
        // A JWT (a long-lived access token often is one): two base64url parts that open "{", and its signature.
        + "|(?<v>eyJ[A-Za-z0-9_-]{10,}\\.eyJ[A-Za-z0-9_-]{10,}\\.[A-Za-z0-9_-]*)";

    /// <summary>
    /// A private key's block: PEM, PGP or SSH2 from its BEGIN line to its END line, or, cut off before its END, through the base64 that
    /// follows; a PuTTY key's private lines; a PEM key encoded in base64 (a kubeconfig's <c>client-key-data</c>).
    /// </summary>
    private const string KeyBlocks =
        "-----BEGIN[A-Z ]{0,40}PRIVATE KEY(?:[ ]BLOCK)?-----(?:[\\s\\S]*?-----END[A-Z ]{0,40}PRIVATE KEY(?:[ ]BLOCK)?-----|[A-Za-z0-9+/=\\s:,.-]*)"
        + "|----[ ]BEGIN[ ]SSH2[ ](?:ENCRYPTED[ ])?PRIVATE[ ]KEY[ ]----(?:[\\s\\S]*?----[ ]END[ ]SSH2[ ](?:ENCRYPTED[ ])?PRIVATE[ ]KEY[ ]----|[A-Za-z0-9+/=\\s:,.\"-]*)"
        + "|Private-Lines:[ \\t]*[0-9]+[ \\t]*\\r?\\n(?<v>(?:[ \\t]*[A-Za-z0-9+/=]{16,}[ \\t]*\\r?\\n?)+)"
        + "|(?<pem>LS0tLS1CRUdJTi[A-Za-z0-9+/=]{60,})";

    /// <summary>How <see cref="SecretForms.Removed"/> (and <see cref="SecretForms.Unchecked"/>) start.</summary>
    private const string Marker = "[removed:";

    /// <summary>A quote around a name or a value, JSON-escaped or not (<c>"</c>, <c>'</c>, <c>\"</c>).</summary>
    private const string Quote = "\\\\?[\"']";

    private const string ApiKeyHeaders = "(?:x-api-key|x-goog-api-key|api-key|apikey|x-api-token|x-auth-token|x-access-token)";
    private const string Credential = "(?<cred>[a-z0-9._~+/=-]{8,})";

    /// <summary>
    /// An authorization's value: after a scheme word (kept), eight characters or more; with none, sixteen or more and opaque, so a phrase
    /// in prose ("authorization: required-for-all-endpoints") is not one.
    /// </summary>
    private const string Authorization =
        "(?:(?:bearer|basic|token|digest|negotiate|ntlm|bot|apikey|jwt|oauth|sso-key|ssws)[ \\t]+" + Credential + "|(?<bare>[a-z0-9._~+/=-]{16,}))";

    /// <summary>
    /// A credential header's value, in a header line, a curl argument or a log (<c>Authorization: Bearer …</c>), or as a quoted name and a
    /// quoted value (<c>"Authorization": "Bearer …"</c>, JSON-escaped too). A quoted name followed by code (<c>{"x-api-key": key}</c>) is
    /// not a value. Names are matched ignoring case.
    /// </summary>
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

    /// <summary>A name's prefix: words joined by <c>_</c>, <c>.</c> or <c>-</c> (<c>db_password</c>, <c>spring.datasource.password</c>).</summary>
    private const string NamePrefix = "(?:[a-z0-9]+[._-])*";

    /// <summary>
    /// A credential field's value in JSON, YAML, INI or code: a quoted name and a quoted value (<c>"access_token": "…"</c>,
    /// <c>"auth": "…"</c>), or a name at a word's start and a value of eight characters or more after <c>=</c> or <c>:</c>
    /// (<c>aws_secret_access_key = …</c>, <c>db_password = "…"</c>). Not a value: one that starts like a placeholder or a variable
    /// (<c>$</c>, <c>{</c>, <c>&lt;</c>, <c>[</c>). An unquoted value ("field") is spared more often than a quoted one: it is often code.
    /// Names are matched ignoring case.
    /// </summary>
    private const string FieldCredentials =
        Quote + NamePrefix + FieldNames + Quote + "[ \\t]*[:=][ \\t]*" + Quote + "(?<cred>[^\"'\\\\\\s<$\\[{][^\"'\\\\\\s]{7,})"
        + "|(?:^|[\\s{,;(])" + NamePrefix + FieldNames + "[ \\t]*[:=][ \\t]*[\"']?(?<field>[^\\s\"'$<{\\[(),;][^\\s\"',;()\\[}]{7,})";

    /// <summary>
    /// An UPPER_SNAKE environment variable whose name ENDS in a credential word (<c>DB_PASSWORD</c>, <c>STRIPE_SECRET_KEY</c>,
    /// <c>SECRET_KEY_BASE</c>), as a <c>.env</c> file or <c>env</c> prints it; <c>SECRET_MANAGER_REGION</c> or <c>TOKEN_ENDPOINT</c> is
    /// not one.
    /// </summary>
    private const string EnvAssignments =
        "(?:^|[\\s;&|'\"])(?:export[ \\t]+)?[A-Z0-9_]*(?:SECRET|TOKEN|PASSWORD|PASSWD|API_KEY|APIKEY|ACCESS_KEY|PRIVATE_KEY|SECRET_KEY|CREDENTIALS?)"
        + "(?:_BASE)?=[\"']?(?<env>[^\\s\"'$<{\\[(][^\\s\"']{7,})";

    /// <summary>
    /// The password of an address's user-info (<c>postgres://app:…@db</c>; a plain dev word such as <c>app</c> is spared, as a "cred"),
    /// or a bare token there (<c>https://…@github.com</c>).
    /// </summary>
    private const string UserInfo =
        "[A-Za-z][A-Za-z0-9+.-]*://(?:[^\\s/?#@:\"'<>]*:(?<cred>[^\\s/?#@\"'<>]+)|(?<v>[A-Za-z0-9._~%+-]{16,}))@";

    private const string QueryValue = "[^&#;\\s\"'<>\\[\\]]";

    /// <summary>
    /// The value of a query or fragment parameter whose name says it is a credential: a password at any length, an OAuth code from
    /// sixteen characters, any other credential from eight. Names are matched ignoring case.
    /// </summary>
    private const string QueryCredentials =
        "[?&;#](?:password|passwd|pwd)=(?<cred>" + QueryValue + "+)"
        + "|[?&;#]code=(?<v>" + QueryValue + "{16,})"
        + "|[?&;#](?:access_token|refresh_token|id_token|token|api_key|apikey|client_secret|auth|jwt|secret|key|signature|x-amz-signature"
        + "|x-amz-security-token|x-goog-signature|sig)=(?<cred>" + QueryValue + "{8,})";

    private const string ConnectionKeys =
        "(?:server|host|data[ ]source|address|addr|user[ ]?id|uid|user|username|database|dbname|initial[ ]catalog|port)";

    /// <summary>A connection string's password value: quoted (any characters but its quote) or not; a plain dev word (<c>app</c>) is spared.</summary>
    private const string ConnectionPassword =
        "(?:password|pwd)[ \\t]*=[ \\t]*(?:\"(?<cred>[^\"\\r\\n]+)\"|'(?<cred>[^'\\r\\n]+)'|(?<cred>[^;\\s\"'&]+))";

    /// <summary>
    /// A connection string's password (<c>Host=db;Password=…</c>, libpq's <c>host=db password=…</c>): only on a line that also names a
    /// host, a user, a database or a port, before or after it; and an Azure storage or service bus account key. Names are matched
    /// ignoring case.
    /// </summary>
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
