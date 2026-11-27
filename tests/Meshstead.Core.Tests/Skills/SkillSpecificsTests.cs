using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meshstead.Skills;

namespace Meshstead.Core.Tests.Skills;

/// <summary>
/// The specifics check (skills spec §5, plan Task 2): which kinds of specific a skill holds and where, never the text, and a
/// pattern that cannot finish counts as found. Each theory has rows that are found, and rows next to them that are not.
/// </summary>
public class SkillSpecificsTests
{
    private static readonly string[] NoNames = [];

    /// <summary>The kinds found in <paramref name="text"/> as a skill body.</summary>
    private static IReadOnlyList<SpecificKind> KindsInBody(string text, params string[] names) =>
        SkillSpecifics.Check("", text, "", [], names).Where(f => f.Place == "body").Select(f => f.Kind).ToList();

    private static void ShouldFind(SpecificKind kind, string text, params string[] names) =>
        KindsInBody(text, names).ShouldContain(kind, $"'{text}' holds {kind}");

    private static void ShouldNotFind(SpecificKind kind, string text, params string[] names) =>
        KindsInBody(text, names).ShouldNotContain(kind, $"'{text}' does not hold {kind}");

    // ---- one theory per kind ----

    [Theory]
    [InlineData("cd /home/member/projects && make")]
    [InlineData("the file is at /Users/Member/Documents/notes.md")]
    [InlineData(@"open D:\Users\member\AppData\Local")]
    [InlineData(@"or z:\users\member")]
    [InlineData("copy it to /root/.ssh/config")]
    [InlineData(@"{ ""dir"": ""C:\\Users\\member\\AppData\\Local"" }")]
    public void a_home_path_is_found(string text) => ShouldFind(SpecificKind.HomePath, text);

    [Theory]
    [InlineData("the /home/ folder")]
    [InlineData("a path such as /home/<name>/projects")]
    [InlineData("go to ~/projects")]
    [InlineData("the root directory and example.com")]
    [InlineData(@"C:\Program Files\Tool")]
    public void text_that_is_not_a_home_path_is_not_found(string text) => ShouldNotFind(SpecificKind.HomePath, text);

    [Theory]
    [InlineData("Ask Will about it", "Will")]
    [InlineData("ask WILL about it", "Will")]
    [InlineData("Will's laptop", "Will")]
    [InlineData("thanks (will)", "Will")]
    [InlineData("Will Member owns the repo", "Will Member")]
    [InlineData("A.Member approved", "A.Member")]
    public void a_persons_name_is_found(string text, string name) => ShouldFind(SpecificKind.PersonName, text, name);

    [Theory]
    [InlineData("a willing helper", "Will")]
    [InlineData("the Willow tree", "Will")]
    [InlineData("a freewill offering", "Will")]
    [InlineData("Williams did it", "Will")]
    [InlineData("AXMember approved", "A.Member")]
    [InlineData("nobody is named here", "Will")]
    public void text_that_only_contains_a_name_inside_a_longer_word_is_not_found(string text, string name) =>
        ShouldNotFind(SpecificKind.PersonName, text, name);

    [Theory]
    [InlineData("ask Will about it")]
    [InlineData("Member approved")]
    [InlineData("will member")]
    [InlineData("Will   Member")]
    [InlineData("Will\nMember")]
    [InlineData("Member, Will")]
    public void a_display_name_is_found_as_a_phrase_and_by_each_of_its_words(string text) =>
        ShouldFind(SpecificKind.PersonName, text, "Will Member");

    [Theory]
    [InlineData("ask Test first", true)]
    [InlineData("TESTER said so", true)]
    [InlineData("test tester", true)]
    [InlineData("test a restore, then schedule", false)]
    [InlineData("- write test in the working directory", false)]
    public void one_word_of_a_longer_name_counts_only_with_a_capital(string text, bool found)
    {
        if (found) ShouldFind(SpecificKind.PersonName, text, "Test Tester");
        else ShouldNotFind(SpecificKind.PersonName, text, "Test Tester");
    }

    [Theory]
    [InlineData("a willing helper")]
    [InlineData("the members agreed")]
    [InlineData("remember this")]
    public void a_display_name_is_not_found_inside_longer_words(string text) =>
        ShouldNotFind(SpecificKind.PersonName, text, "Will Member");

    [Theory]
    [InlineData("ask Xy  Zw")]
    [InlineData("Xy\nZw did it")]
    public void a_name_of_short_words_is_found_as_a_phrase(string text) => ShouldFind(SpecificKind.PersonName, text, "Xy Zw");

    [Theory]
    [InlineData("Xy did it")]
    [InlineData("Zw did it")]
    public void a_name_of_short_words_is_not_found_by_one_of_its_words(string text) => ShouldNotFind(SpecificKind.PersonName, text, "Xy Zw");

    [Fact]
    public void a_name_is_looked_for_from_three_characters_and_blank_names_are_ignored()
    {
        ShouldFind(SpecificKind.PersonName, "Abc did it", "Abc");
        ShouldFind(SpecificKind.PersonName, "Abc did it", "  Abc ");
        ShouldNotFind(SpecificKind.PersonName, "Ab did it", "Ab");
        SkillSpecifics.Check("", "Ab did it,   and so did   ", "", [], ["Ab", "", "  ", "   ", null!]).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("mail member@example.com about it")]
    [InlineData("a.b+tag@sub.example.org")]
    [InlineData("x_y@host.io, then")]
    public void an_email_address_is_found(string text) => ShouldFind(SpecificKind.Email, text);

    [Theory]
    [InlineData("follow @member on the forge")]
    [InlineData("5 @ 3.50 each")]
    [InlineData("user@localhost")]
    [InlineData("v1.2.3 and example.com")]
    public void text_that_is_not_an_email_address_is_not_found(string text) => ShouldNotFind(SpecificKind.Email, text);

    [Theory]
    [InlineData("the box is 10.0.0.11")]
    [InlineData("connect to 192.168.1.20:8080")]
    [InlineData("172.16.5.4")]
    [InlineData("172.31.255.255")]
    [InlineData("100.64.0.1")]
    [InlineData("tailscale 100.127.1.1")]
    [InlineData("metadata at 169.254.169.254")]
    [InlineData("on fd00::1")]
    [InlineData("on FC00:1234::5")]
    [InlineData("link-local fe80::1%eth0")]
    [InlineData("link-local fe90::1")]
    [InlineData("link-local febf::1")]
    [InlineData("addr:fe80::1")]
    [InlineData("ip:fd00::1")]
    [InlineData("192.168.001.005")]
    [InlineData("192.168.01.5")]
    public void an_internal_address_is_found(string text) => ShouldFind(SpecificKind.InternalAddress, text);

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("http://localhost:3000")]
    [InlineData("8.8.8.8")]
    [InlineData("11.0.0.1")]
    [InlineData("172.15.0.1")]
    [InlineData("172.32.0.1")]
    [InlineData("100.63.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("192.169.0.1")]
    [InlineData("169.255.0.1")]
    [InlineData("10.0.0.256")]
    [InlineData("version 1.10.0.0.1")]
    [InlineData("2001:db8::1")]
    [InlineData("::1")]
    [InlineData("fe7f::1")]
    [InlineData("2001:db8:fd00::1")]
    [InlineData("2001::fd00:1")]
    public void text_that_is_not_an_internal_address_is_not_found(string text) => ShouldNotFind(SpecificKind.InternalAddress, text);

    [Theory]
    [InlineData("ping nas.local")]
    [InlineData("build-box.corp is the CI")]
    [InlineData("printer.home.arpa:631")]
    [InlineData("git.internal/repo")]
    [InlineData("http://nas:8080/files")]
    [InlineData("scp member@nas:/srv/backups .")]
    [InlineData("ssh admin@nas")]
    [InlineData("ssh -p 2222 admin@nas")]
    [InlineData("ssh -o A=1 -o B=2 -o C=3 -o D=4 -o E=5 member@nas")]
    [InlineData("ssh -J jump@localhost member@nas")]
    [InlineData("ssh -o ProxyJump=a@localhost member@nas")]
    [InlineData("ssh -J jump@bastion.example.com member@nas")]
    [InlineData("ssh member@localhost && ssh member@nas")]
    [InlineData("redis://cache:6379")]
    [InlineData("ws://homeassistant:8123/api")]
    [InlineData("wss://hass/api")]
    [InlineData("rtsp://camera1/stream")]
    [InlineData("postgresql://db:5432/app")]
    [InlineData("mysql://db/app")]
    [InlineData("amqp://mq:5672")]
    [InlineData(@"open \\nas\share\docs")]
    [InlineData(@"\\NAS01\backups")]
    public void a_host_name_is_found(string text) => ShouldFind(SpecificKind.HostName, text);

    [Theory]
    [InlineData("see example.com")]
    [InlineData("https://example.com/docs")]
    [InlineData("http://localhost:3000")]
    [InlineData("http://127.0.0.1:5000/health")]
    [InlineData("localhost")]
    [InlineData("ssh deploy@example.com")]
    [InlineData("a host such as host.home.example.com")]
    [InlineData("http://<host>:8080")]
    [InlineData("the localhost mapping")]
    [InlineData("redis://localhost:6379")]
    [InlineData("postgresql://localhost/app")]
    [InlineData("redis://cache.example.com:6379")]
    [InlineData("scp member@localhost:/srv .")]
    [InlineData("ssh -p 2222 member@localhost")]
    [InlineData(@"{ ""dir"": ""C:\\Program Files\\Tool"" }")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\\Windows\\System32")]
    public void text_that_is_not_a_host_name_is_not_found(string text) => ShouldNotFind(SpecificKind.HostName, text);

    [Theory]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData("id 507f1f77bcf86cd799439011")]
    [InlineData("account 123456789012")]
    [InlineData("at 1700000000000 ms")]
    public void an_id_is_found(string text) => ShouldFind(SpecificKind.Id, text);

    [Theory]
    [InlineData("v1.2.3")]
    [InlineData("123456")]
    [InlineData("12345678901")]
    [InlineData("507f1f77bcf86cd79943901")]
    [InlineData("3f2504e0-4f89-11d3")]
    [InlineData("deadbeef")]
    public void text_that_is_not_an_id_is_not_found(string text) => ShouldNotFind(SpecificKind.Id, text);

    // ---- where, never what ----

    [Fact]
    public void a_finding_says_where_and_never_what()
    {
        var body = "write to hidden.person@secret-host.example, ask Other Member, see /home/hiddenuser/vault, 192.168.77.5, http://nasbox:81, 987654321098765";
        var findings = SkillSpecifics.Check("", body, "", [], ["Other Member"]);

        findings.Select(f => f.Kind).ShouldBe(
            [SpecificKind.HomePath, SpecificKind.PersonName, SpecificKind.Email, SpecificKind.InternalAddress, SpecificKind.HostName, SpecificKind.Id],
            "the control: all six kinds are found, so the text below has something to leak");
        findings.ShouldAllBe(f => f.Place == "body");

        var shown = string.Join("\n", findings.Select(f => f.ToString())) + "\n" + JsonSerializer.Serialize(findings);
        foreach (var leak in new[] { "hidden.person", "secret-host", "Other", "Member", "hiddenuser", "vault", "192.168.77.5", "nasbox", "987654321098765" })
            shown.ShouldNotContain(leak);
    }

    [Fact]
    public void matches_say_what_and_where()
    {
        var files = new[] { new SkillFile("scripts/run.sh", "echo 'hand this to Other Member, then Other Member again'") };

        SkillSpecifics.Matches("", "Mail bob@example.com, then BOB@example.com.", "", files, ["Other Member"], "tidy-steps").ShouldBe(
        [
            new SpecificMatch(SpecificKind.Email, "body", "bob@example.com"),
            new SpecificMatch(SpecificKind.Email, "body", "BOB@example.com"),
            new SpecificMatch(SpecificKind.PersonName, "scripts/run.sh", "Other Member"),
        ], ignoreOrder: true);
    }

    [Fact]
    public void one_text_many_times_over_is_one_match_and_no_more_are_looked_at()
    {
        // Fifty of the same, then a different address as the fifty-first: past the cap, so it is not looked at.
        var file = new SkillFile("references/log.md",
            string.Concat(Enumerable.Repeat("bob@example.com\n", 50)) + "eve@example.com\n" + string.Concat(Enumerable.Repeat("bob@example.com\n", 120_000)));

        SkillSpecifics.Matches("", "", "", [file], [], "tidy-steps")
            .ShouldBe([new SpecificMatch(SpecificKind.Email, "references/log.md", "bob@example.com")], "eve is the fifty-first look");
    }

    [Fact]
    public void a_large_clean_file_has_only_its_real_findings()
    {
        // Near the 2 MB a skill's files may hold: a busy host must not turn a pattern's scan of it into a finding.
        SkillSpecifics.Check("", "", "", [LargeLog()], ["Other Member"])
            .ShouldBe([new SpecificFinding(SpecificKind.Email, "references/log.md")]);
    }

    private static SkillFile LargeLog() =>
        new("references/log.md", string.Concat(Enumerable.Repeat("bob@example.com\n", 120_000)));

    [Fact]
    public void a_name_inside_a_file_is_found_in_that_file()
    {
        var files = new[]
        {
            new SkillFile("references/clean.md", "Nothing but the steps."),
            new SkillFile("scripts/run.sh", "echo 'hand this to Other Member'"),
        };

        var findings = SkillSpecifics.Check("A tidy skill", "Run the script.", "", files, ["Other Member"]);

        findings.ShouldBe([new SpecificFinding(SpecificKind.PersonName, "scripts/run.sh")]);
    }

    [Fact]
    public void a_name_or_an_id_in_a_file_path_is_found_for_that_file()
    {
        var files = new[]
        {
            new SkillFile("references/will-notes.md", "Nothing to see."),
            new SkillFile("references/3f2504e0-4f89-11d3-9a0c-0305e82c3301.md", "Nothing to see."),
            new SkillFile("references/steps.md", "Nothing to see."),
        };

        var findings = SkillSpecifics.Check("", "Run the steps.", "", files, ["Will"]);

        findings.ShouldBe(
        [
            new SpecificFinding(SpecificKind.Id, "references/3f2504e0-4f89-11d3-9a0c-0305e82c3301.md"),
            new SpecificFinding(SpecificKind.PersonName, "references/will-notes.md"),
        ]);
    }

    [Fact]
    public void the_skill_name_is_a_place_of_its_own()
    {
        var findings = SkillSpecifics.Check(
            description: "runs on 10.0.0.1", body: "id 123456789012", note: "", files: [], peopleNames: ["Will"], name: "will-tax-return");

        findings.ShouldBe(
        [
            new SpecificFinding(SpecificKind.Id, "body"),
            new SpecificFinding(SpecificKind.InternalAddress, "description"),
            new SpecificFinding(SpecificKind.PersonName, "name"),
        ]);
        SkillSpecifics.Check("", "", "", [], ["Will"]).ShouldBeEmpty("no name given, no place named name");
        SkillSpecifics.Check("", "", "", [], ["Will"], name: "tax-return").ShouldBeEmpty("a clean name");
    }

    [Fact]
    public void findings_name_their_place_and_come_in_order_by_place_then_kind()
    {
        var files = new[]
        {
            new SkillFile("references/z.md", "mail a@b.co"),
            new SkillFile("references/a.md", "nothing here"),
            new SkillFile("references/m.md", "at 10.1.2.3 and /root/x"),
        };

        var findings = SkillSpecifics.Check(
            description: "runs on 10.0.0.1",
            body: "id 123456789012, Other Member, a@b.co, /root/x",
            note: "Other Member's laptop",
            files, ["Other Member"]);

        findings.ShouldBe(
        [
            new SpecificFinding(SpecificKind.HomePath, "body"),
            new SpecificFinding(SpecificKind.PersonName, "body"),
            new SpecificFinding(SpecificKind.Email, "body"),
            new SpecificFinding(SpecificKind.Id, "body"),
            new SpecificFinding(SpecificKind.InternalAddress, "description"),
            new SpecificFinding(SpecificKind.PersonName, "note"),
            new SpecificFinding(SpecificKind.HomePath, "references/m.md"),
            new SpecificFinding(SpecificKind.InternalAddress, "references/m.md"),
            new SpecificFinding(SpecificKind.Email, "references/z.md"),
        ]);
    }

    [Fact]
    public void many_matches_of_one_kind_in_one_place_are_one_finding()
    {
        var files = new[] { new SkillFile("references/a.md", "x@y.com"), new SkillFile("references/b.md", "p@q.org") };

        // Kinds with two patterns (an address in IPv4 and IPv6, a host in three shapes) and kinds with several hits are still one finding.
        var findings = SkillSpecifics.Check("", "a@b.co, c@d.co, 10.0.0.1, fd00::1, nas.local, http://nas:8080, ssh admin@nas", "", files, NoNames);

        findings.ShouldBe(
        [
            new SpecificFinding(SpecificKind.Email, "body"),
            new SpecificFinding(SpecificKind.InternalAddress, "body"),
            new SpecificFinding(SpecificKind.HostName, "body"),
            new SpecificFinding(SpecificKind.Email, "references/a.md"),
            new SpecificFinding(SpecificKind.Email, "references/b.md"),
        ]);
    }

    [Fact]
    public void a_clean_procedure_has_no_findings()
    {
        var steps = new StringBuilder("# Deploy the docs site\n\n");
        for (var i = 1; i <= 12; i++)
            steps.AppendLine($"{i}. Run `make step-{i}` and check the output ends with `ok` (build v1.2.{i}).");
        steps.AppendLine("Read https://example.com/docs/deploy and https://github.com/example/tool/releases/tag/v1.2.3 first.");
        steps.AppendLine("Public DNS answers on 8.8.8.8 and 1.1.1.1; the local preview is http://localhost:5000 or http://127.0.0.1:5000/health.");
        steps.AppendLine("Use `ssh <user>@<publish-host>` for the publish host, and a path like /home/<name>/site or ~/site on your own machine.");
        steps.AppendLine("The release line is 2024.11.3, build 4821, and the checksum prefix is deadbeef.");
        for (var i = 13; i <= 24; i++)
            steps.AppendLine($"{i}. Tag the release with `git tag v1.2.{i}`, push it, and wait for CI to finish.");
        steps.AppendLine("Ask the maintainers if a step fails.");
        var body = steps.ToString();
        body.Split('\n').Length.ShouldBeGreaterThan(30, "a deploy checklist of about thirty lines");

        var findings = SkillSpecifics.Check("Deploy the docs site", body, "Worked well on the first try.", [new SkillFile("references/links.md", "See example.org.")],
            ["Other Member", "Admin Person"]);

        findings.ShouldBeEmpty();
    }

    // ---- time ----

    [Fact]
    public void ten_thousand_lines_are_checked_inside_five_seconds()
    {
        // 10,000 lines of dotted words, plus one 50,000-word dotted chain: the shape a nested quantifier such as
        // (\w+\.)+(local|lan) cannot finish on. No findings is part of the claim: a pattern that timed out would show as a finding.
        var lines = Enumerable.Repeat("a.b.c.d.e.f.g", 10_000);
        var chain = string.Concat(Enumerable.Repeat("w.", 50_000)) + "end";
        var body = string.Join("\n", lines) + "\n" + chain;

        var clock = Stopwatch.StartNew();
        var findings = SkillSpecifics.Check("", body, "", [], ["Other Member"]);
        clock.Stop();

        findings.ShouldBeEmpty("clean text, so a timed-out pattern would show here as a finding");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void a_pattern_that_times_out_counts_as_found_and_does_not_throw()
    {
        var catastrophic = new Regex("(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(10));
        var body = new string('a', 50) + "b";

        IReadOnlyList<SpecificFinding> findings = null!;
        Should.NotThrow(() => findings = SkillSpecifics.Check("", body, "", [], [(SpecificKind.Id, catastrophic)]));

        findings.ShouldBe([new SpecificFinding(SpecificKind.Id, "body")]);
    }

    [Fact]
    public void a_pattern_that_times_out_does_not_hide_the_others()
    {
        var catastrophic = new Regex("(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(10));
        var email = new Regex("@", RegexOptions.None, TimeSpan.FromSeconds(1));
        var body = new string('a', 50) + "b@";

        var findings = SkillSpecifics.Check("", body, "", [], [(SpecificKind.Id, catastrophic), (SpecificKind.Email, email), (SpecificKind.HostName, new Regex("zzz"))]);

        findings.ShouldBe([new SpecificFinding(SpecificKind.Email, "body"), new SpecificFinding(SpecificKind.Id, "body")]);
    }

    [Fact]
    public void every_pattern_of_the_check_has_a_match_timeout_for_runaways_only()
    {
        var table = SkillSpecifics.Patterns(["Other Member", "Admin"]);

        table.Select(p => p.Kind).Distinct().Order().ToList().ShouldBe(Enum.GetValues<SpecificKind>().ToList(), "every kind has a pattern");
        table.Count(p => p.Kind == SpecificKind.PersonName).ShouldBe(4, "the phrase and each word of the first name, the word of the second");
        SkillSpecifics.Patterns(["Member", "MEMBER", " Member "]).Count(p => p.Kind == SpecificKind.PersonName).ShouldBe(1, "one name, however it is spelled");
        foreach (var (kind, pattern) in table)
        {
            pattern.MatchTimeout.ShouldNotBe(Regex.InfiniteMatchTimeout, $"a {kind} pattern with no timeout");
            pattern.MatchTimeout.ShouldBe(kind == SpecificKind.PersonName ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10),
                $"a {kind} pattern: names are literals re-checked per listed skill, the fixed patterns must outlast a busy host on a 2 MB file");
        }
    }

    // ---- words ----

    [Theory]
    [InlineData(SpecificKind.HomePath, "a home path")]
    [InlineData(SpecificKind.PersonName, "a person's name")]
    [InlineData(SpecificKind.Email, "an email address")]
    [InlineData(SpecificKind.InternalAddress, "an internal address")]
    [InlineData(SpecificKind.HostName, "a host name")]
    [InlineData(SpecificKind.Id, "an id")]
    public void each_kind_has_its_words(SpecificKind kind, string words) => SkillSpecifics.Words([kind]).ShouldBe(words);

    [Fact]
    public void the_words_read_as_a_sentence()
    {
        SkillSpecifics.Words([SpecificKind.HomePath, SpecificKind.Email, SpecificKind.Id]).ShouldBe("a home path, an email address and an id");
        SkillSpecifics.Words([SpecificKind.PersonName, SpecificKind.HostName]).ShouldBe("a person's name and a host name");
        SkillSpecifics.Words([SpecificKind.Id, SpecificKind.Id]).ShouldBe("an id");
        SkillSpecifics.Words([]).ShouldBe("");
        SkillSpecifics.Words([(SpecificKind)99]).ShouldBe("a specific detail", "a kind added later without words still reads as a phrase");
    }
}
