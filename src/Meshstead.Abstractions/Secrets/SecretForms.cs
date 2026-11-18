using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Meshstead.Secrets;

/// <summary>
/// The spellings a held secret (<see cref="IKnownSecrets"/>) can take in text, and the scrubbing of a call's stored
/// arguments of all of them. <c>web_fetch</c>'s key check (<c>KeyShapes.Carries</c>) looks for these same spellings, so
/// whatever it would refuse to send out is also what is kept out of the stored step.
/// </summary>
public static class SecretForms
{
    /// <summary>The shortest secret looked for; a shorter one would match ordinary text.</summary>
    public const int MinLength = 8;

    /// <summary>
    /// What stands where a held secret was, in a call's stored arguments, a tool's result or a prompt; and, in a tool's result, where
    /// something shaped like a key was (<c>KeyShapes.Mask</c>).
    /// </summary>
    public const string Removed = "[removed: a key]";

    /// <summary>What stands for every string of a call's stored arguments when the held secrets could not be listed.</summary>
    public const string Unchecked = "[removed: could not be checked for keys]";

    /// <summary>
    /// The answer to a call whose arguments could not be checked for keys: it is refused before it is sent, and a grant of
    /// one stored that way is refused too, so no tool ever runs on <see cref="Unchecked"/> placeholders.
    /// </summary>
    public const string NotChecked = "The call couldn't be checked for keys, so it wasn't run; ask again.";

    /// <summary>
    /// The same rule as <see cref="NotChecked"/>, for a prompt: when the held secrets can't be listed, the model is not called, and
    /// the turn fails with this sentence.
    /// </summary>
    public const string PromptNotChecked = "The conversation couldn't be checked for keys, so it wasn't sent; ask again.";

    /// <summary>
    /// The shortest provider key taken out of what a tool answers and what a model is sent (the provider directory's
    /// <see cref="IKnownSecrets.ContentFloor"/>), so a placeholder key (a local model's "sk-local", "lm-studio") cuts no word out of a
    /// page or a chat. Every other source's secrets are taken out from <see cref="MinLength"/>. Also the length from which a secret is
    /// found in any case (<see cref="HeldSecrets"/>).
    /// </summary>
    public const int ContentMinLength = 20;

    /// <summary>
    /// The secret's encodings besides itself: lower-case hex of its UTF-8 bytes (to be matched ignoring case, so upper-case
    /// hex is found too) and, for each of the three byte alignments, the base64 and base64url characters that the secret
    /// alone decides, whatever bytes come before or after it (so it is found inside a longer encoded string).
    /// </summary>
    public static List<(string Text, StringComparison Comparison)> Encodings(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var bytes = Encoding.UTF8.GetBytes(secret);
        var encodings = new List<(string, StringComparison)> { (Convert.ToHexStringLower(bytes), StringComparison.OrdinalIgnoreCase) };
        for (var filler = 0; filler < 3; filler++)
        {
            var padded = new byte[filler + bytes.Length];
            bytes.CopyTo(padded, filler);
            var b64 = Convert.ToBase64String(padded).TrimEnd('=');
            // In front: each filler byte puts its own character in, and the next one is shared with the secret.
            var skip = filler switch { 0 => 0, 1 => 2, _ => 3 };
            // Behind: an incomplete last group ends in a character shared with whatever byte follows.
            var drop = padded.Length % 3 == 0 ? 0 : 1;
            var core = b64[skip..^drop];
            encodings.Add((core, StringComparison.Ordinal));
            var url = core.Replace('+', '-').Replace('/', '_');
            if (url != core) encodings.Add((url, StringComparison.Ordinal));
        }
        return encodings;
    }

    /// <summary>
    /// <paramref name="argumentsJson"/> with every held secret in <paramref name="secrets"/> (of <see cref="MinLength"/>
    /// characters or more) taken out of every string in it, keys included: as it is, %-encoded (in part or whole, up to three
    /// times over), as hex, or as base64. Each spelling found is replaced with <see cref="Removed"/>; a string that would still
    /// hold one in another view (<see cref="HeldSecrets"/>) is replaced whole. Arguments that hold none are returned exactly as given.
    /// When <paramref name="secrets"/> is null (they could not be listed) every string is replaced with <see cref="Unchecked"/>.
    /// Text that is not JSON is scrubbed as one string.
    /// </summary>
    public static string Scrub(string argumentsJson, IReadOnlyList<string>? secrets) =>
        ScrubPrepared(argumentsJson, secrets is null ? null : HeldSecrets.Of(secrets));

    /// <summary><see cref="Scrub(string, IReadOnlyList{string})"/>, with the held secrets already prepared (null: they could not be listed).</summary>
    public static string ScrubPrepared(string argumentsJson, HeldSecrets? held)
    {
        ArgumentNullException.ThrowIfNull(argumentsJson);
        if (held is { IsEmpty: true }) return argumentsJson;

        string Clean(string text) => held is null ? Unchecked : held.Clean(text);

        try
        {
            // JsonDocument, not JsonNode: it reads a repeated property name (which JSON allows, and a provider's nested
            // value can carry) without throwing, and gives every string with its escapes undone.
            using var doc = JsonDocument.Parse(argumentsJson);
            var changed = false;
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
                Write(doc.RootElement, writer, Clean, ref changed);
            return changed ? Encoding.UTF8.GetString(buffer.WrittenSpan) : argumentsJson;
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            // Not JSON, or JSON this can't walk: scrubbed as one string, which takes any key anywhere in the text.
            return argumentsJson.Length == 0 ? argumentsJson : Clean(argumentsJson);
        }
    }

    /// <summary>
    /// <paramref name="text"/> (a tool name or a call id, say) with every held secret in it replaced as <see cref="Scrub"/>
    /// replaces one in a string; <see cref="Unchecked"/> when <paramref name="secrets"/> is null. Text holding none is
    /// returned as given.
    /// </summary>
    public static string ScrubText(string text, IReadOnlyList<string>? secrets)
    {
        ArgumentNullException.ThrowIfNull(text);
        return secrets is null ? Unchecked : HeldSecrets.Of(secrets).Clean(text);
    }

    /// <summary>
    /// <paramref name="text"/>, a tool's result or a message of a prompt, with every one of <paramref name="held"/> taken out in every
    /// spelling, as <see cref="ScrubText"/> takes one out; <see cref="Unchecked"/> when <paramref name="held"/> is null (they could not
    /// be listed). <paramref name="removed"/> is how many markers that put in: a count to log, never what stood there. Which secrets are
    /// in <paramref name="held"/> is the caller's: each source's own floor (<see cref="IKnownSecrets.ContentFloor"/>).
    /// </summary>
    public static string ScrubContent(string text, HeldSecrets? held, out int removed)
    {
        ArgumentNullException.ThrowIfNull(text);
        var scrubbed = held is null ? Unchecked : held.Clean(text);
        removed = scrubbed == text ? 0 : Math.Max(1, Markers(scrubbed) - Markers(text));
        return scrubbed;
    }

    /// <summary>
    /// <paramref name="text"/> without ANSI escape sequences (colour, cursor: ESC, '[', parameters, a final character), which can split
    /// a key in a command's coloured output (<c>grep --color</c>). Text without ESC is returned as given.
    /// </summary>
    public static string WithoutAnsi(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains('\u001b')) return text;
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\u001b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                var j = i + 2;
                while (j < text.Length && text[j] is >= '0' and <= '?') j++;
                while (j < text.Length && text[j] is >= ' ' and <= '/') j++;
                if (j < text.Length) { i = j; continue; }
            }
            builder.Append(text[i]);
        }
        return builder.ToString();
    }

    private static int Markers(string text)
    {
        var count = 0;
        for (var at = text.IndexOf(Removed, StringComparison.Ordinal); at >= 0; at = text.IndexOf(Removed, at + Removed.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static void Write(JsonElement element, Utf8JsonWriter writer, Func<string, string> clean, ref bool changed)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    var name = clean(property.Name);
                    if (name != property.Name) changed = true;
                    // Every property is kept, a repeated name too: what is stored has the shape the model sent.
                    writer.WritePropertyName(name);
                    Write(property.Value, writer, clean, ref changed);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) Write(item, writer, clean, ref changed);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var text = element.GetString()!;
                var cleaned = clean(text);
                if (cleaned != text) changed = true;
                writer.WriteStringValue(cleaned);
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}

/// <summary>
/// The secrets held now, each with its spellings (<see cref="SecretForms.Encodings"/>), built once for a listing and used for every text
/// that listing checks: a prompt's every message, or one answer. A text is searched once for every spelling at the same time
/// (<see cref="SearchValues{T}"/>); only a text that holds one is rewritten. A spelling found is replaced with
/// <see cref="SecretForms.Removed"/>. A text that still holds one in another view of it takes the whole text with it: %-decoded (up to
/// three times), JSON-unescaped (<c>\u002B</c>, <c>\/</c>), HTML-decoded (<c>&amp;#43;</c>), with whitespace removed (base64 or hex
/// wrapped over lines), or with ANSI colour removed. A secret of <see cref="SecretForms.ContentMinLength"/> characters or more is found in
/// any case. Out of reach, and so out of scope: gzip, base64 of base64, reversed or interleaved text, a secret split across two answers
/// or messages, and any encryption; the model never holds a held secret, so it cannot make these itself.
/// </summary>
public sealed class HeldSecrets
{
    private const int MaxDecodes = 3;

    private readonly List<(string Text, StringComparison Comparison)> _spellings = [];
    private readonly SearchValues<string>? _exact;
    private readonly SearchValues<string>? _anyCase;

    private HeldSecrets(IEnumerable<string> secrets)
    {
        foreach (var secret in secrets.Where(s => s is { Length: >= SecretForms.MinLength }).Distinct(StringComparer.Ordinal))
        {
            _spellings.Add((secret, secret.Length >= SecretForms.ContentMinLength ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            var escaped = Uri.EscapeDataString(secret);
            if (escaped != secret) _spellings.Add((escaped, StringComparison.OrdinalIgnoreCase));
            _spellings.AddRange(SecretForms.Encodings(secret));
            LongestSpelling = Math.Max(LongestSpelling, 3 * Encoding.UTF8.GetByteCount(secret));
        }
        var exact = _spellings.Where(s => s.Comparison == StringComparison.Ordinal).Select(s => s.Text).Distinct(StringComparer.Ordinal).ToArray();
        var anyCase = _spellings.Where(s => s.Comparison != StringComparison.Ordinal).Select(s => s.Text).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _exact = exact.Length > 0 ? SearchValues.Create(exact, StringComparison.Ordinal) : null;
        _anyCase = anyCase.Length > 0 ? SearchValues.Create(anyCase, StringComparison.OrdinalIgnoreCase) : null;
    }

    /// <summary>The secrets of <paramref name="secrets"/> of <see cref="SecretForms.MinLength"/> characters or more; shorter ones are not looked for.</summary>
    public static HeldSecrets Of(IEnumerable<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        return new HeldSecrets(secrets);
    }

    public bool IsEmpty => _spellings.Count == 0;

    /// <summary>The most characters any spelling of any of them takes (every byte %-encoded): how far a cut must keep clear of.</summary>
    public int LongestSpelling { get; }

    /// <summary><paramref name="text"/> without any of them, as the type's summary says; as given when it holds none.</summary>
    public string Clean(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (IsEmpty) return text;
        if (!AnyIn(text)) return Holds(text) ? SecretForms.Removed : text;
        var cleaned = text;
        foreach (var (spelling, comparison) in _spellings) cleaned = cleaned.Replace(spelling, SecretForms.Removed, comparison);
        return Holds(cleaned) ? SecretForms.Removed : cleaned;
    }

    private bool AnyIn(ReadOnlySpan<char> text) =>
        (_exact is not null && text.IndexOfAny(_exact) >= 0) || (_anyCase is not null && text.IndexOfAny(_anyCase) >= 0);

    /// <summary>Whether a view of <paramref name="text"/> other than itself holds one; each view is made only when it could differ.</summary>
    private bool Holds(string text)
    {
        if (AnyIn(text)) return true;
        if (text.Contains('%') && Decodes(text)) return true;
        if (text.Contains('\\') && JsonUnescaped(text) is { } unescaped && (AnyIn(unescaped) || Decodes(unescaped))) return true;
        if (text.Contains('&') && WebUtility.HtmlDecode(text) is { } decoded && decoded != text && AnyIn(decoded)) return true;
        if (text.Contains('\u001b') && AnyIn(SecretForms.WithoutAnsi(text))) return true;
        return text.AsSpan().IndexOfAny(" \t\r\n") >= 0 && AnyIn(WithoutWhitespace(text));
    }

    private bool Decodes(string text)
    {
        var current = text;
        for (var i = 0; i < MaxDecodes; i++)
        {
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(current);
            }
            catch (UriFormatException)
            {
                return false;
            }
            if (decoded == current) return false;
            if (AnyIn(decoded)) return true;
            current = decoded;
        }
        return false;
    }

    /// <summary>The text with JSON's escapes undone (<c>\uXXXX</c>, <c>\/</c>, <c>\"</c>, <c>\\</c>, <c>\n</c> and the rest); null when it has none.</summary>
    private static string? JsonUnescaped(string text)
    {
        var builder = new StringBuilder(text.Length);
        var changed = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '\\' || i + 1 >= text.Length) { builder.Append(c); continue; }
            var next = text[i + 1];
            if (next == 'u' && i + 5 < text.Length && ushort.TryParse(text.AsSpan(i + 2, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var code))
            {
                builder.Append((char)code);
                i += 5;
                changed = true;
                continue;
            }
            char? plain = next switch { '/' => '/', '"' => '"', '\\' => '\\', '\'' => '\'', 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', _ => null };
            if (plain is { } p) { builder.Append(p); i++; changed = true; }
            else builder.Append(c);
        }
        return changed ? builder.ToString() : null;
    }

    private static string WithoutWhitespace(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text) if (c is not (' ' or '\t' or '\r' or '\n')) builder.Append(c);
        return builder.ToString();
    }

}
