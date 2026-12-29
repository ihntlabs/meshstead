using System.Text;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Core.Tests.Egress;

/// <summary>
/// The egress wire between the sandbox service and the core: each line has one spelling, it reads back as it was written, and every
/// other shape is refused. A preamble is read only with the core's own token, and a core with no token, or a short one, reads none.
/// </summary>
public class EgressWireTests
{
    private const string Token = "egress-token-0123456789-abcdefghijkl";
    private const string Person = "p-0123456789abcdef0123456789abcdef-helper";
    private const string Room = "r-0123456789abcdef0123456789abcdef-helper";
    private const string Scratch = "s-0123456789abcdef0123456789abcdef";
    private const string V = EgressWire.Version;

    /// <summary>The shortest token read, 32 characters: written as a figure, not as the constant, so a changed minimum goes red.</summary>
    private static readonly string Shortest = Token[..32];

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    /// <summary>A token that makes <c>V token Person CONNECT pypi.org 443\n</c> exactly <paramref name="bytes"/> long.</summary>
    private static string TokenFor(int bytes) => new('t', bytes - $"{V}  {Person} CONNECT pypi.org 443\n".Length);

    public static TheoryData<EgressKind, string, string, int, string> Preambles => new()
    {
        { EgressKind.Connect, Person, "pypi.org", 443, Token },
        { EgressKind.Http, Room, "example.org", 80, Token },
        { EgressKind.Connect, Scratch, "[::1]", 443, Token },
        { EgressKind.Connect, Person, "192.168.1.20", 8780, Token },
        // The shortest token read, with case kept in the host.
        { EgressKind.Connect, Person, "Files_Pythonhosted.ORG", 1, Shortest },
        { EgressKind.Connect, Person, new string('a', EgressWire.MaxHostLength), 65535, Token },
        // The longest line read: exactly 1,024 bytes.
        { EgressKind.Connect, Person, "pypi.org", 443, TokenFor(EgressWire.MaxPreambleBytes) },
    };

    [Theory]
    [MemberData(nameof(Preambles))]
    public void a_preamble_is_written_in_its_one_spelling_and_reads_back(EgressKind kind, string key, string host, int port, string token)
    {
        var preamble = new EgressPreamble(key, kind, host, port);

        EgressWire.TryFormatPreamble(preamble, token, out var line).ShouldBeTrue();

        Encoding.ASCII.GetString(line).ShouldBe($"{V} {token} {key} {(kind == EgressKind.Connect ? "CONNECT" : "HTTP")} {host} {port}\n");
        EgressWire.TryParsePreamble(line, token, out var read).ShouldBeTrue();
        read.ShouldBe(preamble);
        // Its printed form leaves the host out, which may carry a secret.
        read.ToString().ShouldBe($"EgressPreamble {{ Key = {key}, Kind = {kind}, Port = {port} }}");
    }

    public static TheoryData<string, string> MalformedPreambles => new()
    {
        // The token: another, one character short or long, missing; and a core with no token reads nothing, not even an empty one.
        { $"{V} wrong-token-0123456789-abcdefghijkl {Person} CONNECT pypi.org 443\n", Token },
        { $"{V} {Token[..^1]} {Person} CONNECT pypi.org 443\n", Token },
        { $"{V} {Token}x {Person} CONNECT pypi.org 443\n", Token },
        { $"{V}  {Person} CONNECT pypi.org 443\n", Token },
        { $"{V}  {Person} CONNECT pypi.org 443\n", "" },
        // A matching token one character under the shortest read.
        { $"{V} {Shortest[..^1]} {Person} CONNECT pypi.org 443\n", Shortest[..^1] },
        // A byte over 0x7E where the token has a "?", which ASCII decoding would read it as.
        { $"{V} egress-token-0123456789-abcdefghij\u00ffl {Person} CONNECT pypi.org 443\n", "egress-token-0123456789-abcdefghij?l" },
        // The line: unterminated, CRLF, a second line, spaces at either end, a tab, the wrong version, a field short or over.
        { $"{V} {Token} {Person} CONNECT pypi.org 443", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org 443\r\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org 443\n\n", Token },
        { $" {V} {Token} {Person} CONNECT pypi.org 443\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org 443 \n", Token },
        { $"{V}\t{Token} {Person} CONNECT pypi.org 443\n", Token },
        { $"MESHSTEAD-EGRESS/2 {Token} {Person} CONNECT pypi.org 443\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org 443 443\n", Token },
        { "", Token },
        { "\n", Token },
        // Over 1,024 bytes, though every field is good.
        { $"{V} {TokenFor(EgressWire.MaxPreambleBytes + 1)} {Person} CONNECT pypi.org 443\n", TokenFor(EgressWire.MaxPreambleBytes + 1) },
        // The key: not one WorkspaceKey makes.
        { $"{V} {Token} p-nope CONNECT pypi.org 443\n", Token },
        { $"{V} {Token} {Person.ToUpperInvariant()} CONNECT pypi.org 443\n", Token },
        { $"{V} {Token} p-0123456789abcdef0123456789abcdef CONNECT pypi.org 443\n", Token },
        // The kind.
        { $"{V} {Token} {Person} connect pypi.org 443\n", Token },
        { $"{V} {Token} {Person} GET pypi.org 443\n", Token },
        // The host: userinfo, a zone, a path, a byte outside ASCII, a NUL, one character over the limit.
        { $"{V} {Token} {Person} CONNECT user@pypi.org 443\n", Token },
        { $"{V} {Token} {Person} CONNECT [fe80::1%eth0] 443\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org/simple 443\n", Token },
        { $"{V} {Token} {Person} CONNECT p\u00fdpi.org 443\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi\0.org 443\n", Token },
        { $"{V} {Token} {Person} CONNECT {new string('a', EgressWire.MaxHostLength + 1)} 443\n", Token },
        // The port: out of range, or not its one spelling.
        { $"{V} {Token} {Person} CONNECT pypi.org 0\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org 65536\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org 0443\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org +443\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org 443a\n", Token },
        { $"{V} {Token} {Person} CONNECT pypi.org 4430000\n", Token },
    };

    [Theory]
    [MemberData(nameof(MalformedPreambles))]
    public void any_other_preamble_is_refused(string line, string token)
    {
        // Latin-1 keeps a character over 0x7F as one byte over 0x7F, as a client would send it.
        EgressWire.TryParsePreamble(Encoding.Latin1.GetBytes(line), token, out var read).ShouldBeFalse();
        read.ShouldBeNull();
    }

    /// <summary>The writer frames only what the reader reads back, so one row per field is enough: the reader's rows above hold the rest.</summary>
    public static TheoryData<string, EgressKind, string, int, string> Unwritable => new()
    {
        { "p-nope", EgressKind.Connect, "pypi.org", 443, Token },
        { Person, (EgressKind)7, "pypi.org", 443, Token },
        { Person, EgressKind.Connect, "pypi org", 443, Token },
        { Person, EgressKind.Connect, "pypi.org", 0, Token },
        { Person, EgressKind.Connect, "pypi.org", 443, "" },
        { Person, EgressKind.Connect, "pypi.org", 443, TokenFor(EgressWire.MaxPreambleBytes + 1) },
    };

    [Theory]
    [MemberData(nameof(Unwritable))]
    public void a_preamble_the_core_would_refuse_is_not_written(string key, EgressKind kind, string host, int port, string token)
    {
        EgressWire.TryFormatPreamble(new EgressPreamble(key, kind, host, port), token, out var line).ShouldBeFalse();
        line.ShouldBeNull();
    }

    [Fact]
    public void every_answer_is_written_in_its_one_spelling_reads_back_and_has_its_sentence()
    {
        (EgressAnswer Answer, string Wire, string? Says)[] answers =
        [
            (EgressAnswer.Ok, "OK\n", null),
            (EgressAnswer.No(EgressRefusal.Off), "NO Off\n", "workspace network is off; an admin can turn it on in Admin → Sandbox"),
            (EgressAnswer.No(EgressRefusal.NoCommand), "NO NoCommand\n", "no command was running in this workspace"),
            (EgressAnswer.No(EgressRefusal.TooFast), "NO TooFast\n", "too many connection attempts; slow down"),
            (EgressAnswer.No(EgressRefusal.HttpNotOpen), "NO HttpNotOpen\n", "plain http is closed; use https"),
            (EgressAnswer.No(EgressRefusal.Port, 22), "NO Port 22\n", "port 22 is closed"),
            (EgressAnswer.No(EgressRefusal.Local), "NO Local\n", "on the local network or a special address"),
            (EgressAnswer.No(EgressRefusal.IPv6), "NO IPv6\n", "IPv6 addresses aren't reached; the name needs an IPv4 address"),
            (EgressAnswer.No(EgressRefusal.NoAddress), "NO NoAddress\n", "the name has no address"),
            (EgressAnswer.No(EgressRefusal.CarriesKey), "NO CarriesKey\n", "the name carries something shaped like a key or token"),
            (EgressAnswer.No(EgressRefusal.TooMany, 64), "NO TooMany 64\n", "64 connections were already open in this workspace"),
            (EgressAnswer.No(EgressRefusal.BadRequest), "NO BadRequest\n", "the proxy request couldn't be read"),
            (EgressAnswer.No(EgressRefusal.Unreachable, 65535), "NO Unreachable 65535\n", "it could not be reached within 65535 seconds"),
            (EgressAnswer.No(EgressRefusal.GitUnavailable), "NO GitUnavailable\n", "git credentials are unavailable; reconnect in Settings > Connections"),
            (EgressAnswer.No(EgressRefusal.GitAmbiguous), "NO GitAmbiguous\n", "another command makes the git credential ambiguous; try again when it ends"),
            (EgressAnswer.No(EgressRefusal.GitRefused), "NO GitRefused\n", "the request is not an allowlisted Git smart-HTTP operation"),
            (EgressAnswer.No(EgressRefusal.ApiRefused), "NO ApiRefused\n", "the request is not one the signed route takes"),
            (EgressAnswer.No(EgressRefusal.NotAllowed), "NO NotAllowed\n", "host is not on the org's workspace network allow-list; an admin can allow it in Admin → Sandbox"),
            (EgressAnswer.No(EgressRefusal.UnattendedGuard), "NO UnattendedGuard\n", "blocked by the unattended code-ship guard (protected branch push, PR merge, release, or restricted repo write)"),
            (EgressAnswer.No(EgressRefusal.SecretHostMismatch), "NO SecretHostMismatch\n", "a host-bound secret cannot be sent to this host"),
            (EgressAnswer.No(EgressRefusal.SecretRefreshFailed), "NO SecretRefreshFailed\n", "the connected account token expired and could not be refreshed; reconnect it in Settings → Integrations"),
            (EgressAnswer.No(EgressRefusal.SecretLocationNotAllowed), "NO SecretLocationNotAllowed\n", "a host-bound secret can only be sent in request headers unless URL or body substitution is enabled for it"),
        ];

        // One row for OK and one for every code.
        answers.Select(a => a.Answer.Refused).ShouldBe(new EgressRefusal?[] { null }.Concat(Enum.GetValues<EgressRefusal>().Cast<EgressRefusal?>()), ignoreOrder: true);
        foreach (var (answer, wire, says) in answers)
        {
            Encoding.ASCII.GetString(EgressWire.FormatAnswer(answer)).ShouldBe(wire);
            EgressWire.TryParseAnswer(Ascii(wire), out var read).ShouldBeTrue(wire);
            read.ShouldBe(answer, wire);
            if (answer.Refused is { } why) EgressWire.Says(why, answer.Figure).ShouldBe(says);
            Ascii(wire).Length.ShouldBeLessThan(EgressWire.MaxAnswerBytes);
        }
    }

    [Theory]
    // Not exactly OK and one newline.
    [InlineData("OK")]
    [InlineData("OK\r\n")]
    [InlineData("ok\n")]
    [InlineData(" OK\n")]
    [InlineData("OK \n")]
    [InlineData("OK\nOK\n")]
    [InlineData("YES\n")]
    [InlineData("")]
    [InlineData("\n")]
    // A refusal: no code, a code that is not one by its exact name (a number, a list, an end), a figure missing, unwanted or misspelt.
    [InlineData("NO\n")]
    [InlineData("NO \n")]
    [InlineData("NO  Off\n")]
    [InlineData("NO Off \n")]
    [InlineData("NO off\n")]
    [InlineData("NO 0\n")]
    [InlineData("NO Off,NoCommand\n")]
    [InlineData("NO SwitchedOff\n")]
    [InlineData("NO Nope\n")]
    [InlineData("NO Off 5\n")]
    [InlineData("NO Port\n")]
    [InlineData("NO TooMany\n")]
    [InlineData("NO Port 0\n")]
    [InlineData("NO Port 65536\n")]
    [InlineData("NO Port 080\n")]
    [InlineData("NO Port 22 22\n")]
    public void any_other_answer_is_refused(string line)
    {
        EgressWire.TryParseAnswer(Ascii(line), out var read).ShouldBeFalse();
        read.ShouldBeNull();
    }

    [Theory]
    [InlineData(EgressRefusal.Port, 0)]
    [InlineData(EgressRefusal.Port, 65536)]
    [InlineData(EgressRefusal.TooMany, -1)]
    [InlineData(EgressRefusal.Off, 5)]
    [InlineData((EgressRefusal)99, 0)]
    public void a_refusal_whose_figure_does_not_fit_its_code_cannot_be_made_or_said(EgressRefusal why, int figure)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => EgressAnswer.No(why, figure));
        Should.Throw<ArgumentOutOfRangeException>(() => EgressWire.Says(why, figure));
    }
}
