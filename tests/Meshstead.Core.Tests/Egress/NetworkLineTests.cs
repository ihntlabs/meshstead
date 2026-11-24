using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

/// <summary>
/// A command's Network line (<see cref="NetworkLine"/>), in the Copy table's words: every verdict's sentence, the bytes, the count,
/// the note of a cut, the rows left out, and a line with no connection.
/// </summary>
public class NetworkLineTests
{
    private static EgressRow Allowed(string host, long up, long down, int count = 1, EgressEnd? cut = null) =>
        new(host, 443, EgressAnswer.Ok, count, up, down, cut);

    private static EgressRow Refused(string? host, int port, EgressRefusal why, int figure = 0, int count = 1, EgressEnd? cut = null) =>
        new(host, port, EgressAnswer.No(why, figure), count, 0, 0, cut);

    private static EgressRecord Of(params EgressRow[] rows) => Of(0, rows);

    private static EgressRecord Of(int more, params EgressRow[] rows) =>
        new(rows.Count(r => r.Verdict.Refused is null), rows.Count(r => r.Verdict.Refused is not null), rows.Sum(r => r.Up), rows.Sum(r => r.Down),
            rows, more);

    private static readonly Dictionary<string, (EgressRecord Record, string Line)> Cases = new()
    {
        ["no connections"] = (EgressRecord.Empty, "Network: no connections."),
        ["one allowed"] = (Of(Allowed("pypi.test", 9_000, 3_100_000)), "Network: pypi.test:443 ↓ 3.1 MB ↑ 9 KB"),
        ["several of one host"] = (Of(Allowed("pypi.test", 9_000, 3_100_000, count: 4)), "Network: pypi.test:443 ↓ 3.1 MB ↑ 9 KB (4 connections)"),
        ["cut when the command ended"] = (Of(Allowed("files.test", 0, 512, cut: EgressEnd.CommandEnded)),
            "Network: files.test:443 ↓ 512 B ↑ 0 B, cut when the command ended"),
        ["cut when switched off"] = (Of(Allowed("files.test", 0, 512, count: 2, cut: EgressEnd.SwitchedOff)),
            "Network: files.test:443 ↓ 512 B ↑ 0 B (2 connections), cut when workspace network was turned off"),
        ["cut when its Git connection was revoked"] = (Of(Allowed("git.test", 0, 512, cut: EgressEnd.ConnectionRevoked)),
            "Network: git.test:443 ↓ 512 B ↑ 0 B, cut when its Git connection was revoked"),
        ["closed and idle ends need no note"] = (Of(Allowed("a.test", 1, 1, cut: EgressEnd.Closed), Allowed("b.test", 1, 1, cut: EgressEnd.Idle)),
            "Network: a.test:443 ↓ 1 B ↑ 1 B · b.test:443 ↓ 1 B ↑ 1 B"),
        ["refused, with its figure"] = (Of(Refused("files.test", 80, EgressRefusal.Port, 80), Refused("files.test", 443, EgressRefusal.TooMany, 64, count: 3)),
            "Network: files.test:80 refused: port 80 is closed · files.test:443 refused: 64 connections were already open in this workspace (3 connections)"),
        ["allowed and refused, in the record's order"] = (Of(Allowed("pypi.test", 9_000, 3_100_000, count: 4), Refused("192.168.1.20", 8780, EgressRefusal.Local)),
            "Network: pypi.test:443 ↓ 3.1 MB ↑ 9 KB (4 connections) · 192.168.1.20:8780 refused: on the local network or a special address"),
        ["the rows left out"] = (Of(3, Allowed("pypi.test", 1, 1)), "Network: pypi.test:443 ↓ 1 B ↑ 1 B · 3 more"),
    };

    public static TheoryData<string> CaseNames => [.. Cases.Keys];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void the_line_says_each_row_in_the_copys_words(string name)
    {
        var (record, line) = Cases[name];

        NetworkLine.Of(record).ShouldBe(line);
    }

    [Theory]
    [InlineData(999, "999 B")]
    [InlineData(1_000, "1 KB")]
    [InlineData(9_049, "9 KB")]
    [InlineData(9_960, "10 KB")]
    [InlineData(999_499, "999 KB")]
    [InlineData(999_999, "1 MB")]
    [InlineData(3_149_999, "3.1 MB")]
    [InlineData(2_000_000_000, "2 GB")]
    public void sizes_are_written_in_decimal_units(long bytes, string said) => NetworkLine.Size(bytes).ShouldBe(said);

    /// <summary>
    /// The secrets rule (egress, Tasks 3 and 7): a name that carries something shaped like a key is never written. The rule is the
    /// verdict's, not the missing host's: a <see cref="EgressRefusal.CarriesKey"/> row is written as "(a name carrying a key)" even when it
    /// was built with its host kept, and a row of any other verdict still names its host.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("sk-ant-api03-Zx9Qw8Er7Ty6Ui5Op4As3Df2Gh1Jk0.leak.test")]
    public void a_name_carrying_a_key_is_never_written_on_the_line(string? host)
    {
        var record = Of(Refused(host, 443, EgressRefusal.CarriesKey, count: 2), Refused("192.168.1.20", 443, EgressRefusal.Local));

        var line = NetworkLine.Of(record);

        line.ShouldBe("Network: (a name carrying a key) refused: the name carries something shaped like a key or token (2 connections)"
            + " · 192.168.1.20:443 refused: on the local network or a special address");
        if (host is not null)
        {
            line.ShouldNotContain(host);
            line.ShouldNotContain("Zx9Qw8Er7Ty6");
        }
    }
}
