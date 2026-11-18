using Meshstead.Connections;

namespace Meshstead.Core.Tests.Connections;

/// <summary>
/// Where a connection's secret may be sent (HA-first plan, Task T2): an address a person types reads as one canonical origin or as
/// none. That text is what is recorded, listed and bound into the sealed secret, so two spellings of one place must be one origin, and
/// a spelling that could be read as two different addresses is no origin. Invisible characters are written as escapes here, never typed.
/// </summary>
public class OriginTests
{
    private const string Zws = "\u200B";
    private const string Rlo = "\u202E";
    private const string Lri = "\u2066";
    private const string FullwidthOne = "\uFF11";
    private const string FullwidthZero = "\uFF10";

    /// <summary>A valid address with spaces after it, to <paramref name="length"/> characters: the spaces are not part of the address, so only the length can refuse it.</summary>
    private static string PaddedTo(int length) => "http://10.0.0.20:8123".PadRight(length);

    [Theory]
    // The control: an address on the local network, a name over https (the scheme's port), the same with a different case and
    // a trailing dot and slash, and an IPv6 address in brackets.
    [InlineData("http://10.0.0.20:8123", "http://10.0.0.20:8123")]
    [InlineData("https://ha.example.com", "https://ha.example.com:443")]
    [InlineData("http://HA.Example.com.:8123/", "http://ha.example.com:8123")]
    [InlineData("http://[fd00::5]:8123", "http://[fd00::5]:8123")]
    // The recorded form is the canonical one, not the typed text: an IPv4 address in any spelling is its dotted-decimal form.
    [InlineData("http://0x0a.0.0.20:8123", "http://10.0.0.20:8123")]
    [InlineData("http://167772180:8123", "http://10.0.0.20:8123")]
    [InlineData("http://10.1:8123", "http://10.0.0.1:8123")]
    // The port is the address's own: an IPv6 literal keeps its port, and the scheme's default is written out.
    [InlineData("http://[fd00::5]:9999", "http://[fd00::5]:9999")]
    [InlineData("http://10.0.0.20", "http://10.0.0.20:80")]
    [InlineData("https://10.0.0.20", "https://10.0.0.20:443")]
    [InlineData("https://ha.example.com:8443/", "https://ha.example.com:8443")]
    // IPv6 groups may start with zeros.
    [InlineData("http://[fd00::0005]:8123", "http://[fd00::5]:8123")]
    // An IPv6 address is lower case and short; an IPv4-mapped one is the IPv4 address it carries, whichever way it is written.
    [InlineData("http://[FD00:0:0:0:0:0:0:5]:8123", "http://[fd00::5]:8123")]
    [InlineData("http://[::ffff:10.0.0.20]:8123", "http://10.0.0.20:8123")]
    [InlineData("http://[::FFFF:A00:14]:8123", "http://10.0.0.20:8123")]
    // The scheme's case does not matter; a name with an underscore, and a single-label name, are names.
    [InlineData("HtTpS://x.example", "https://x.example:443")]
    [InlineData("http://home_assistant.lan:8123", "http://home_assistant.lan:8123")]
    [InlineData("http://homeassistant:8123", "http://homeassistant:8123")]
    // A name stays a name (what it answers is the classifier's business): .local is host text, not refused here.
    [InlineData("http://ha.local:8123", "http://ha.local:8123")]
    // A name in Unicode is its ASCII form; a fullwidth digit is the digit it stands for, so the address is read as it looks.
    [InlineData("http://b\u00FCcher.example:8123", "http://xn--bcher-kva.example:8123")]
    [InlineData("http://" + FullwidthOne + FullwidthZero + ".0.0.20:8123", "http://10.0.0.20:8123")]
    // Spaces, a tab or a line end around the whole text are not part of it.
    [InlineData("  http://10.0.0.20:8123  ", "http://10.0.0.20:8123")]
    [InlineData("\thttp://10.0.0.20:8123\r\n", "http://10.0.0.20:8123")]
    public void an_address_reads_as_one_origin(string typed, string canonical)
    {
        // Given an address as typed, When it is read, Then it is the canonical origin
        Origin.TryParse(typed, out var origin).ShouldBeTrue(typed);
        origin.ToString().ShouldBe(canonical);

        // And the canonical text reads as itself, so what is recorded can be read back as the same origin
        Origin.TryParse(canonical, out var again).ShouldBeTrue(canonical);
        again.ShouldBe(origin);
        origin.IsHttps.ShouldBe(canonical.StartsWith("https://", StringComparison.Ordinal));
    }

    public static TheoryData<string> Refused() =>
    [
        // The plan's rows: a zoned IPv6 address (by name and by number), another scheme, user-info, a path, a query, a fragment,
        // no scheme at all, nothing at all, and one character over the limit.
        "http://[fe80::1%25eth0]:8123", "http://[fe80::1%251]:8123", "ftp://x", "ftp://10.0.0.20:8123", "http://user@x:8123", "http://x:8123/api",
        "http://x:8123/?a=1", "http://x:8123#f", "x:8123", "", PaddedTo(Origin.MaxLength + 1),
        // Not an address of a service: no host, a bare scheme, a relative or scheme-less form, a lone host and port.
        "http://", "http:///", "//x:8123", "ha.local:8123", "   ", "https:x", "http:/x",
        // User-info in each shape, including one that reads like a port and one that hides a second host.
        "http://user:pw@x:8123", "http://@x:8123", "http://x:8123@10.0.0.20", "http://a@b@c",
        // More than the host: a second slash, a query or fragment straight after the host, a path that is only a dot.
        "http://x:8123//", "http://x:8123?a=1", "http://x:8123/#", "http://x:8123/.",
        // Characters nobody can see: a zero-width space inside the host, between the host and the port and at the end, a right-to-left
        // override, an isolate, a space, a tab, a newline, a backslash (read as a slash by some readers).
        "http://10.0.0." + Zws + "20:8123", "http://10.0.0.20" + Zws + ":8123", "http://x.example" + Zws, "http://" + Rlo + "x.example",
        "http://x.example" + Lri, "http://10.0.0.20 :8123", "http://10.0.0.20\t:8123", "http://10.0.0.20\n:8123", "http://10.0.0.20\\:8123",
        // An address part written with a leading zero: octal to .NET, decimal to a person, so neither is taken. Also fullwidth, and in
        // an integer.
        "http://10.0.0.020:8123", "http://010.0.0.20:8123", "http://0167772180:8123", "http://10.0.0." + FullwidthZero + "2" + FullwidthZero + ":8123",
        "http://0x0a.0.0.020:8123", "http://[::ffff:10.0.0.020]:8123",
        // Ports that are not ports: zero, too large, negative, a word, an empty one.
        "http://x:0", "http://x:65536", "http://x:99999", "http://x:-1", "http://x:abc", "http://x:",
        // Names that are not host names: a wildcard, an empty label, a leading hyphen, punctuation, a space (all refused before the name is
        // looked at), and a name ending in a number, which an address reader could take for an address in some spelling.
        "http://*.lan:8123", "http://a..b:8123", "http://-a.example", "http://a,b.lan", "http://a!b.lan", "http://a b.example",
        "http://10.0.0.300.5:8123", "http://example.123", "http://1.2.3.4.5",
        // A percent escape in the host.
        "http://10%2e0.0.20:8123", "http://%31%30.0.0.20:8123",
    ];

    [Theory]
    [MemberData(nameof(Refused))]
    public void an_address_that_is_not_one_origin_reads_as_none(string typed)
    {
        // Given text that is not one place, When it is read, Then it is no origin
        Origin.TryParse(typed, out var origin).ShouldBeFalse(typed.Length > 100 ? typed[..100] + "..." : typed);
        origin.ShouldBe(default);
    }

    [Fact]
    public void no_text_is_no_origin()
    {
        Origin.TryParse(null, out var origin).ShouldBeFalse();
        origin.ShouldBe(default);
    }

    [Theory]
    [InlineData("http://10.0.0.20:8123", "http://0x0a.0.0.20:8123")]
    [InlineData("http://10.0.0.20:8123", "http://167772180:8123")]
    [InlineData("http://10.0.0.20:8123", "HTTP://10.0.0.20:8123/")]
    [InlineData("http://10.0.0.20:8123", "http://[::ffff:10.0.0.20]:8123")]
    [InlineData("http://10.0.0.20:8123", "http://[::ffff:a00:14]:8123")]
    [InlineData("http://[fd00::5]:8123", "http://[FD00:0:0:0:0:0:0:5]:8123")]
    [InlineData("https://ha.example.com:443", "https://HA.example.com.")]
    public void two_spellings_of_one_place_are_sealed_under_the_same_bytes(string one, string another)
    {
        // Given two spellings of one place, each read as an origin and bound into a connection's sealed secret
        static byte[] Bound(string typed)
        {
            Origin.TryParse(typed, out var origin).ShouldBeTrue(typed);
            return new SecretBinding(Guid.Empty, Guid.Empty, Guid.Empty, "home_assistant", "Home", [origin.ToString()]).Encode();
        }

        // When the bytes are compared, Then they are the same
        Bound(one).ShouldBe(Bound(another));
    }

    [Theory]
    [InlineData("http://10.0.0.20:8123", "https://10.0.0.20:8123")]
    [InlineData("http://10.0.0.20:8123", "http://10.0.0.20:8124")]
    [InlineData("http://10.0.0.20:8123", "http://10.0.0.21:8123")]
    [InlineData("https://ha.example.com", "https://ha.example.org")]
    public void two_different_places_are_sealed_under_different_bytes(string one, string another)
    {
        static byte[] Bound(string typed)
        {
            Origin.TryParse(typed, out var origin).ShouldBeTrue(typed);
            return new SecretBinding(Guid.Empty, Guid.Empty, Guid.Empty, "home_assistant", "Home", [origin.ToString()]).Encode();
        }

        Bound(one).ShouldNotBe(Bound(another));
    }

    [Fact]
    public void the_longest_text_that_is_read_is_two_thousand_and_forty_eight_characters()
    {
        // Given a valid address padded with spaces to exactly the limit, and one padded a character more
        var atLimit = PaddedTo(Origin.MaxLength);
        var over = PaddedTo(Origin.MaxLength + 1);

        // When both are read, Then the first is an origin and the second is not: only the length tells them apart
        atLimit.Length.ShouldBe(Origin.MaxLength);
        Origin.TryParse(atLimit, out var origin).ShouldBeTrue("the address at the limit is valid");
        origin.ToString().ShouldBe("http://10.0.0.20:8123");
        Origin.TryParse(over, out _).ShouldBeFalse();
    }
}
