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
            Convert.ToBase64String([0x01, 0x02, .. bytes]).Replace('+', '-').Replace('/', '_'),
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

    [Theory]
    [MemberData(nameof(ContentSpellings))]
    public void a_held_secret_in_a_result_is_removed_in_each_spelling(string spelling)
    {
        var scrubbed = SecretForms.ScrubContent($"line one\nthe value is {spelling}.\nline three", [Token], out var removed);

        scrubbed.ShouldBe($"line one\nthe value is {SecretForms.Removed}.\nline three");
        removed.ShouldBe(1);
    }

    public static TheoryData<string> ContentSpellings()
    {
        var bytes = Encoding.UTF8.GetBytes(Token);
        return new()
        {
            Token,
            Uri.EscapeDataString(Token),
            Convert.ToHexStringLower(bytes),
            Convert.ToHexString(bytes),
            Convert.ToBase64String(bytes).TrimEnd('='),
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
        };
    }

    [Fact]
    public void ordinary_text_around_a_held_secret_survives_byte_for_byte()
    {
        var before = string.Concat(Enumerable.Repeat("Dear Jeff, the meeting moved to Thursday. ", 240));
        var after = string.Concat(Enumerable.Repeat("Ünïcode and \"quotes\" & <tags> stay as written. ", 200));

        var scrubbed = SecretForms.ScrubContent(before + Token + after, [Token], out var removed);

        scrubbed.ShouldBe(before + SecretForms.Removed + after);
        removed.ShouldBe(1);
    }

    [Fact]
    public void a_short_held_secret_cuts_nothing_from_a_result()
    {
        // A local model's placeholder key: under twenty characters, it would cut ordinary words out of a page.
        const string text = "the word placeholder-key stays";

        SecretForms.ScrubContent(text, ["placeholder-key"], out var removed).ShouldBeSameAs(text);
        removed.ShouldBe(0);
        SecretForms.Scrub(text, ["placeholder-key"]).ShouldContain(SecretForms.Removed, customMessage: "a call's arguments are still scrubbed of it");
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
        const string text = "nothing to take out [removed: a key] already";

        SecretForms.ScrubContent(text, [Token], out var removed).ShouldBeSameAs(text);
        removed.ShouldBe(0);
    }
}
