using System.Text;
using System.Text.Json;
using Meshstead.Secrets;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>A call's stored arguments hold no held secret, in any of the spellings <c>web_fetch</c>'s key check looks for.</summary>
public class SecretFormsTests
{
    private const string Key = "zq9-PLAIN-key-000111222333";

    private static string Args(object value) => JsonSerializer.Serialize(value);

    /// <summary>Every fragment of the key of eight characters or more: none of them may survive.</summary>
    private static void HoldsNoPartOfTheKey(string text)
    {
        for (var start = 0; start + 8 <= Key.Length; start++)
            text.ShouldNotContain(Key.Substring(start, 8));
        // The markers themselves count as a key to web_fetch (KeyShapes), so they are taken out before asking about the rest.
        KeyShapes.Carries(text.Replace(SecretForms.Removed, "").Replace(SecretForms.Unchecked, ""), [Key]).ShouldBeFalse();
    }

    public static TheoryData<string> Spellings()
    {
        var bytes = Encoding.UTF8.GetBytes(Key);
        return new()
        {
            Key,
            Uri.EscapeDataString(Key),
            string.Concat(bytes.Select(b => $"%{b:X2}")),
            string.Concat(bytes.Select(b => $"%25{b:X2}")),
            // Only some characters encoded: no single spelling of the whole key is there to replace.
            "zq9%2DPLAIN-key-000111222333",
            Convert.ToHexStringLower(bytes),
            Convert.ToHexString(bytes),
            Convert.ToBase64String(bytes),
            Convert.ToBase64String([0x01, .. bytes]),
            Convert.ToBase64String([0x01, 0x02, .. bytes]),
        };
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public void a_held_secret_in_any_spelling_is_removed(string spelling)
    {
        var scrubbed = SecretForms.Scrub(Args(new { url = $"https://x.example/?k={spelling}&page=2" }), [Key]);

        HoldsNoPartOfTheKey(scrubbed);
        scrubbed.ShouldContain(SecretForms.Removed);
        KeyShapes.Carries($"https://x.example/?k={spelling}", [Key]).ShouldBeTrue("the key check looks for this same spelling");
    }

    [Fact]
    public void only_the_secret_goes_and_the_rest_stays()
    {
        var scrubbed = SecretForms.Scrub(Args(new { url = $"https://x.example/?k={Key}&page=2" }), [Key]);

        using var doc = JsonDocument.Parse(scrubbed);
        doc.RootElement.GetProperty("url").GetString().ShouldBe($"https://x.example/?k={SecretForms.Removed}&page=2");
    }

    [Fact]
    public void secrets_are_found_at_any_depth_and_in_keys()
    {
        var scrubbed = SecretForms.Scrub(Args(new Dictionary<string, object>
        {
            ["outer"] = new { inner = new[] { "fine", $"x{Key}y" } },
            [Key] = 1,
        }), [Key]);

        HoldsNoPartOfTheKey(scrubbed);
        using var doc = JsonDocument.Parse(scrubbed);
        doc.RootElement.GetProperty("outer").GetProperty("inner")[0].GetString().ShouldBe("fine");
        doc.RootElement.GetProperty(SecretForms.Removed).GetInt32().ShouldBe(1);
    }

    [Fact]
    public void a_json_escaped_secret_is_found()
    {
        // The model's arguments are JSON: a key spelled with escapes is the same string once read.
        var escaped = "{\"url\":\"https://x.example/?k=" + string.Concat(Key.Select(c => $"\\u{(int)c:X4}")) + "\"}";
        escaped.ShouldNotContain(Key[..8], Case.Sensitive, "escaped, the key is not in the text as it is");

        // Read back as the JSON it is: the escapes would hide the key from a check of the text alone.
        using var doc = JsonDocument.Parse(SecretForms.Scrub(escaped, [Key]));
        var url = doc.RootElement.GetProperty("url").GetString().ShouldNotBeNull();
        HoldsNoPartOfTheKey(url);
        url.ShouldBe($"https://x.example/?k={SecretForms.Removed}");
    }

    [Fact]
    public void a_nested_duplicate_key_does_not_throw_and_hides_no_secret()
    {
        // JSON allows a repeated name; a provider's nested value can carry one through to the stored arguments.
        const string plain = """{"a":{"x":1,"x":2}}""";
        Should.NotThrow(() => SecretForms.Scrub(plain, [Key])).ShouldBe(plain);
        Should.NotThrow(() => SecretForms.Scrub(plain, null)).ShouldNotContain("\"a\"");

        var withKey = "{\"a\":{\"x\":\"k=" + Key + "\",\"x\":\"" + string.Concat(Key.Select(c => $"\\u{(int)c:X4}")) + "\"}}";
        var scrubbed = Should.NotThrow(() => SecretForms.Scrub(withKey, [Key]));

        HoldsNoPartOfTheKey(scrubbed);
        using var doc = JsonDocument.Parse(scrubbed);
        doc.RootElement.GetProperty("a").EnumerateObject().Select(p => $"{p.Name}={p.Value.GetString()}").ToList()
            .ShouldBe(new List<string> { $"x=k={SecretForms.Removed}", $"x={SecretForms.Removed}" });
    }

    [Fact]
    public void arguments_without_a_secret_are_returned_exactly_as_given()
    {
        const string args = """{ "url" : "https://x.example/?k=plain",  "n": 1 }""";

        SecretForms.Scrub(args, [Key]).ShouldBeSameAs(args);
        SecretForms.Scrub(args, []).ShouldBeSameAs(args);
        SecretForms.Scrub(args, ["short"]).ShouldBeSameAs(args, "a secret under eight characters is not looked for");
    }

    [Fact]
    public void when_the_secrets_cannot_be_listed_every_string_is_removed()
    {
        // Keys are strings too: nothing the model wrote is kept when nothing can be shown not to hold a key.
        var scrubbed = SecretForms.Scrub(Args(new { url = $"https://x.example/?k={Key}", nested = new object[] { "a", 3 } }), null);

        HoldsNoPartOfTheKey(scrubbed);
        scrubbed.ShouldNotContain("x.example");
        scrubbed.ShouldNotContain("url");
        using var doc = JsonDocument.Parse(scrubbed);
        var only = doc.RootElement.EnumerateObject().First();
        only.Name.ShouldBe(SecretForms.Unchecked);
        only.Value.GetString().ShouldBe(SecretForms.Unchecked);
        SecretForms.Scrub(Args(new[] { "a", "b" }), null).ShouldBe($"[\"{SecretForms.Unchecked}\",\"{SecretForms.Unchecked}\"]");
    }

    [Fact]
    public void text_that_is_not_json_is_scrubbed_as_one_string()
    {
        HoldsNoPartOfTheKey(SecretForms.Scrub($"{{\"url\": \"{Key}", [Key]));
        SecretForms.Scrub("", [Key]).ShouldBe("");
    }

    // ---------------------------------------------------------------- A result's text and a prompt's (ScrubContent)

    /// <summary>A held secret of twenty characters or more, shaped like no well-known key.</summary>
    private const string Token = "ztk-PLAIN-content-7Qf2Lm9XaB4c";

    /// <summary>A held secret whose base64 holds '+' and '/' at every alignment, so its base64url differs from it ('-' and '_').</summary>
    private const string Tilde = "zq9~~~>?PLAIN-key-0001-???~~~";

    private static HeldSecrets Held(params string[] secrets) => HeldSecrets.Of(secrets);

    private static string Scrubbed(string text, params string[] secrets) => SecretForms.ScrubContent(text, Held(secrets), out _);

    [Theory]
    [MemberData(nameof(ContentSpellings))]
    public void a_held_secret_in_a_result_is_removed_in_each_spelling(string spelling)
    {
        var scrubbed = SecretForms.ScrubContent($"line one\nthe value is {spelling}.\nline three", Held(Token), out var removed);

        scrubbed.ShouldBe($"line one\nthe value is {SecretForms.Removed}.\nline three");
        removed.ShouldBe(1);
    }

    public static TheoryData<string> ContentSpellings()
    {
        var bytes = Encoding.UTF8.GetBytes(Token);
        return new()
        {
            Token,
            Convert.ToHexStringLower(bytes),
            Convert.ToHexString(bytes),
            Convert.ToBase64String(bytes).TrimEnd('='),
            // A secret of twenty characters or more is found in any case.
            Token.ToUpperInvariant(),
        };
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void base64url_and_base64_of_a_held_secret_are_each_removed_at_each_alignment(int before)
    {
        var bytes = Enumerable.Repeat((byte)'{', before).Concat(Encoding.UTF8.GetBytes(Tilde)).ToArray();
        var b64 = Convert.ToBase64String(bytes);
        var b64url = b64.Replace('+', '-').Replace('/', '_');
        b64.ShouldContain("+", customMessage: "the example must tell base64 from base64url");
        b64.ShouldContain("/", customMessage: "the example must tell base64 from base64url");

        foreach (var spelling in new[] { b64, b64url })
        {
            Scrubbed($"value {spelling} end", Tilde).ShouldNotContain(spelling[4..^4]);
            SecretForms.Scrub(Args(new { v = spelling }), [Tilde]).ShouldContain(SecretForms.Removed, customMessage: "a call's arguments too");
        }
    }

    /// <summary>
    /// Each row: a view of the text a held secret hides in that is not one of its spellings. A hit takes the whole text, as a
    /// %-decoded one does.
    /// </summary>
    public static TheoryData<string, string> HiddenViews()
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Token + Token));
        return new()
        {
            { "JSON-escaped", "{\"v\":\"" + string.Concat(Token.Select(c => c == '-' ? "\\u002D" : c.ToString())) + "\"}" },
            { "base64 wrapped over lines", string.Join("\n", b64.Chunk(20).Select(c => new string(c))) },
            { "hex wrapped over lines", string.Join("\n  ", Convert.ToHexStringLower(Encoding.UTF8.GetBytes(Token)).Chunk(16).Select(c => new string(c))) },
            { "HTML entities", string.Concat(Token.Select(c => $"&#{(int)c};")) },
            { "ANSI colour inside it", Token[..10] + "\u001b[01;31m" + Token[10..] + "\u001b[m" },
        };
    }

    [Theory]
    [MemberData(nameof(HiddenViews))]
    public void a_held_secret_hidden_in_another_view_of_the_text_takes_the_text_with_it(string what, string text)
    {
        SecretForms.ScrubContent(text, Held(Token), out var removed).ShouldBe(SecretForms.Removed, what);
        removed.ShouldBe(1, what);
    }

    [Fact]
    public void ordinary_text_around_a_held_secret_survives_byte_for_byte()
    {
        var before = string.Concat(Enumerable.Repeat("Dear Jeff, the meeting moved to Thursday. ", 240));
        var after = string.Concat(Enumerable.Repeat("Ünïcode and \"quotes\" & <tags> stay as written. ", 200));

        var scrubbed = SecretForms.ScrubContent(before + Token + after, Held(Token), out var removed);

        scrubbed.ShouldBe(before + SecretForms.Removed + after);
        removed.ShouldBe(1);
    }

    /// <summary>
    /// Each row: a source (the real provider directory, or any other), a held secret, and whether it is taken out of an answer or a
    /// prompt. Provider keys count from twenty characters (placeholders); every other source's from eight, but under twenty only a
    /// secret unlike ordinary text: six different characters (a separator line is not one) and, under sixteen, two of lower case, upper
    /// case and digits. A call's
    /// arguments are scrubbed of each from eight, whatever it is.
    /// </summary>
    [Theory]
    [InlineData("provider", "pQ7zK2mX9vB4nR6tY1w", false)]
    [InlineData("provider", "pQ7zK2mX9vB4nR6tY1wE", true)]
    [InlineData("connection", "pQ7zK2m", false)]
    [InlineData("connection", "pQ7zK2mX", true)]
    [InlineData("connection", "sunshine", false)]
    [InlineData("connection", "12345678", false)]
    [InlineData("connection", "https://", false)]
    [InlineData("connection", "</div><div", false)]
    [InlineData("connection", "================", false)]
    [InlineData("connection", "abababababababab", false)]
    [InlineData("connection", "abcdabcdabcdabcd", false)]
    [InlineData("connection", "qwhzkfmprtxvbnly", true)]
    [InlineData("connection", "qwhz kfmp rtxv bnly", true)]
    public void a_held_secret_is_taken_out_of_content_from_its_sources_floor_when_unlike_ordinary_text(string source, string secret, bool removed)
    {
        IKnownSecrets from = source == "provider"
            ? new Meshstead.Providers.ProviderDirectory(new Dictionary<string, Meshstead.Providers.ProviderSettings>(), null!, null!)
            : new OtherSource();

        var listed = from.ForContent([secret]).ToList();
        var scrubbed = SecretForms.ScrubContent($"the word {secret} stays", HeldSecrets.Of(listed), out _);

        scrubbed.Contains(secret, StringComparison.Ordinal).ShouldBe(!removed, $"{source}, {secret}");
        SecretForms.Scrub(Args(new { v = secret }), [secret]).Contains(SecretForms.Removed, StringComparison.Ordinal)
            .ShouldBe(secret.Length >= SecretForms.MinLength, "a call's arguments are scrubbed from eight, whatever the source");
    }

    [Fact]
    public void a_secret_saved_with_spaces_is_found_without_them_too()
    {
        // An app password is shown in four groups; the service prints it joined.
        SecretForms.ScrubContent("IMAP pass: qwhzkfmprtxvbnly ok", Held("qwhz kfmp rtxv bnly"), out var removed)
            .ShouldBe($"IMAP pass: {SecretForms.Removed} ok");
        removed.ShouldBe(1);
    }

    /// <summary>
    /// A call's arguments get only the raw, %-encoded, hex and base64 spellings and the %-decoded rule: no other view and no any-case
    /// match, so a file's content is never replaced whole because a held secret appears in it across a space or a line (review 2, D1).
    /// </summary>
    [Fact]
    public void a_calls_arguments_are_not_wiped_by_a_view_of_them()
    {
        // An upper-cased copy and base64 wrapped over lines: views an answer has, which a write must not get.
        var wrapped = string.Join("\n", Convert.ToBase64String(Encoding.UTF8.GetBytes(Token)).Chunk(16).Select(c => new string(c)));
        var file = Args(new { path = "notes/a.txt", content = "Long notes...\nThe sun shines; the sun shine was nice.\nphone 1234 5678\nmodel: lm-\n studio\n"
            + $"id {Token.ToUpperInvariant()}\nblob:\n{wrapped}\nend" });

        SecretForms.Scrub(file, ["sunshine", "12345678", "lm-studio", Token]).ShouldBeSameAs(file);
        // The same content as an answer is not wiped either, by short secrets split across a space (D3).
        var text = JsonDocument.Parse(file).RootElement.GetProperty("content").GetString()!;
        SecretForms.ScrubContent(text, Held("Ab3dEf9hIj"), out _).ShouldBeSameAs(text);
        SecretForms.ScrubContent(text, Held(Token), out _).ShouldBe(SecretForms.Removed, "the control: as an answer, the views find it");
        SecretForms.ScrubContent("code Ab3dE f9hIj here", Held("Ab3dEf9hIj"), out _).ShouldBe("code Ab3dE f9hIj here");
    }

    [Fact]
    public void the_longest_spelling_is_three_characters_for_each_utf8_byte()
    {
        // Every byte %-encoded: what a cut must keep clear of. Longer than the secret in characters, and longer again for a multi-byte one.
        HeldSecrets.Of([new string('k', 2_000)]).LongestSpelling.ShouldBe(6_000);
        HeldSecrets.Of(["zké-🔑-PLAIN-1234567"]).LongestSpelling.ShouldBe(3 * Encoding.UTF8.GetByteCount("zké-🔑-PLAIN-1234567"));
    }

    [Fact]
    public void a_result_whose_secrets_cannot_be_listed_is_not_shown()
    {
        SecretForms.ScrubContent($"holds {Token}", null, out var removed).ShouldBe(SecretForms.Unchecked);
        removed.ShouldBe(1);
    }

    [Fact]
    public void a_result_holding_no_secret_is_returned_as_given_and_counts_none()
    {
        const string text = "nothing to take out [removed: a key] already, and a word list: alpha beta gamma";

        SecretForms.ScrubContent(text, Held(Token), out var removed).ShouldBeSameAs(text);
        removed.ShouldBe(0);
    }

    /// <summary>The order of the cleaning: a held secret that holds a key shape is found whole before the mask cuts its key-shaped half.</summary>
    [Fact]
    public void a_held_secret_that_holds_a_key_shape_goes_whole()
    {
        var pair = "AK" + "IAIOSFODNN7EXAMPLE:wJalrXUtnFEMIK7MDENGbPxRfiCY";

        var clean = AnswerText.Clean($"creds {pair} end", Held(pair), out var removed, out var masked);

        clean.ShouldBe($"creds {SecretForms.Removed} end");
        clean.ShouldNotContain("wJalrXUtnFEMI");
        (removed, masked).ShouldBe((1, 0));
    }

    private sealed class OtherSource : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
