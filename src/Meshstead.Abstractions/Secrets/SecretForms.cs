using System.Buffers;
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
    /// The shortest held secret taken out of what a tool answers and what a model is sent (<see cref="ScrubContent"/>). Longer than
    /// <see cref="MinLength"/>, so a short placeholder key (a local model's "sk-local", say) cuts no word out of a page or a chat; a
    /// connection's secret is always longer.
    /// </summary>
    public const int ContentMinLength = 20;

    /// <summary>How many times %-encoding is undone, as <c>KeyShapes.Forms</c> does.</summary>
    private const int MaxDecodes = 3;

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
    /// hold one once %-decoded is replaced whole. Arguments that hold none are returned exactly as given. When
    /// <paramref name="secrets"/> is null (they could not be listed) every string is replaced with <see cref="Unchecked"/>.
    /// Text that is not JSON is scrubbed as one string.
    /// </summary>
    public static string Scrub(string argumentsJson, IReadOnlyList<string>? secrets)
    {
        ArgumentNullException.ThrowIfNull(argumentsJson);
        var held = secrets?.Where(s => s is { Length: >= MinLength }).Distinct(StringComparer.Ordinal)
            .Select(s => (Secret: s, Encodings: Encodings(s))).ToList();
        if (held is { Count: 0 }) return argumentsJson;

        string Clean(string text) => held is null ? Unchecked : CleanString(text, held);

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
        if (secrets is null) return Unchecked;
        var held = secrets.Where(s => s is { Length: >= MinLength }).Distinct(StringComparer.Ordinal)
            .Select(s => (Secret: s, Encodings: Encodings(s))).ToList();
        return held.Count == 0 ? text : CleanString(text, held);
    }

    /// <summary>
    /// <paramref name="text"/>, a tool's result or a message of a prompt, with every held secret in <paramref name="secrets"/> of
    /// <see cref="ContentMinLength"/> characters or more taken out in every spelling, as <see cref="ScrubText"/> takes one out;
    /// <see cref="Unchecked"/> when <paramref name="secrets"/> is null (they could not be listed). <paramref name="removed"/> is how
    /// many markers that put in: a count to log, never what stood there.
    /// </summary>
    public static string ScrubContent(string text, IReadOnlyList<string>? secrets, out int removed)
    {
        ArgumentNullException.ThrowIfNull(text);
        var scrubbed = ScrubText(text, secrets?.Where(s => s is { Length: >= ContentMinLength }).ToList());
        removed = scrubbed == text ? 0 : Math.Max(1, Markers(scrubbed) - Markers(text));
        return scrubbed;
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

    private static string CleanString(string text, List<(string Secret, List<(string Text, StringComparison Comparison)> Encodings)> held)
    {
        var cleaned = text;
        foreach (var (secret, encodings) in held)
        {
            cleaned = cleaned.Replace(secret, Removed, StringComparison.Ordinal);
            cleaned = cleaned.Replace(Uri.EscapeDataString(secret), Removed, StringComparison.OrdinalIgnoreCase);
            foreach (var (encoded, comparison) in encodings) cleaned = cleaned.Replace(encoded, Removed, comparison);
        }
        // Anything still there in some %-decoded form (a secret partly encoded, say) takes the whole string with it.
        return Holds(cleaned, held) ? Removed : cleaned;
    }

    private static bool Holds(string text, List<(string Secret, List<(string Text, StringComparison Comparison)> Encodings)> held)
    {
        var current = text;
        for (var i = 0; i <= MaxDecodes; i++)
        {
            foreach (var (secret, encodings) in held)
            {
                if (current.Contains(secret, StringComparison.Ordinal)) return true;
                foreach (var (encoded, comparison) in encodings)
                    if (current.Contains(encoded, comparison)) return true;
            }
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(current);
            }
            catch (UriFormatException)
            {
                return false;
            }
            if (decoded == current) break;
            current = decoded;
        }
        return false;
    }
}
