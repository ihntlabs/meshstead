using System.Text.RegularExpressions;

namespace Meshstead.Skills;

/// <summary>
/// The specifics check: finds the things in a skill that belong to one conversation (a home path, a person's name, an email
/// address, an internal address, a host name, an id) and says which kind and where, never the text found.
/// </summary>
/// <remarks>
/// Every pattern has a match timeout. A pattern that hits it counts as <b>found</b> for its kind at that place (the fail-closed
/// direction: the skill stays in this conversation) and never throws out of <see cref="Check(string, string, string, IReadOnlyList{SkillFile}, IReadOnlyCollection{string}, string)"/>,
/// so a write is never failed by the check. The patterns are written to be linear in the length of the text (measured on 2 MB texts
/// of hostile shapes); the look-behinds that start a match at the start of a run of its own characters keep a match from beginning
/// inside a longer token. The timeout is there to stop a pattern that has run away, not to bound ordinary work: it is set well above
/// what a fixed pattern takes on the largest text a skill may hold (<see cref="SkillLimits.MaxFilesBytes"/>), about twenty times its
/// slowest measured scan, so a busy host does not in practice turn a clean skill's scan into a finding (a clock can never promise it
/// outright). A person's name is its escaped words with whitespace between them and keeps a short timeout
/// (<see cref="NameTimeoutMilliseconds"/>), because the skills digest re-checks the names of each listed skill that has a name finding.
/// </remarks>
public static partial class SkillSpecifics
{
    /// <summary>
    /// The longest one fixed pattern may spend on one text before it counts as found: far above a linear pattern's time on the largest
    /// text a skill may hold, so only a runaway reaches it.
    /// </summary>
    internal const int TimeoutMilliseconds = 10_000;

    /// <summary>The same for a person's name (escaped words, found or not in a few milliseconds on the largest text).</summary>
    internal const int NameTimeoutMilliseconds = 500;

    /// <summary>A person's name shorter than this is not looked for (too many ordinary words).</summary>
    internal const int MinNameChars = 3;

    private const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const RegexOptions Cs = RegexOptions.CultureInvariant;

    // ---- the fixed patterns (the person-name patterns depend on who is in the org, see Patterns) ----

    /// <summary>/home/&lt;name&gt;, /Users/&lt;name&gt;, C:\Users\&lt;name&gt; (any drive, and the escaped C:\\Users\\&lt;name&gt; of a settings file), /root/. Case does not matter: that errs toward flagging.</summary>
    [GeneratedRegex(@"/home/[A-Za-z0-9_][A-Za-z0-9._-]*|/Users/[A-Za-z0-9_][A-Za-z0-9._-]*|[A-Za-z]:\\{1,2}Users\\{1,2}[A-Za-z0-9_][^\s\\/]*|/root/", Ci, TimeoutMilliseconds)]
    private static partial Regex HomePathPattern();

    /// <summary>local@domain.tld. The look-behind keeps a long run of local-part characters from being rescanned from every position.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}", Cs, TimeoutMilliseconds)]
    private static partial Regex EmailPattern();

    /// <summary>10/8, 172.16/12, 192.168/16, 100.64/10 and 169.254/16 (an octet may have a leading zero); not 127.0.0.1, not a longer dotted number.</summary>
    [GeneratedRegex(
        @"(?<![\d.])(?:" +
        @"10(?:\.(?:25[0-5]|2[0-4]\d|[01]?\d?\d)){3}" +
        @"|172\.(?:1[6-9]|2\d|3[01])(?:\.(?:25[0-5]|2[0-4]\d|[01]?\d?\d)){2}" +
        @"|192\.168(?:\.(?:25[0-5]|2[0-4]\d|[01]?\d?\d)){2}" +
        @"|100\.(?:6[4-9]|[7-9]\d|1[01]\d|12[0-7])(?:\.(?:25[0-5]|2[0-4]\d|[01]?\d?\d)){2}" +
        @"|169\.254(?:\.(?:25[0-5]|2[0-4]\d|[01]?\d?\d)){2}" +
        @")(?!\d|\.\d)", Cs, TimeoutMilliseconds)]
    private static partial Regex InternalIpv4Pattern();

    /// <summary>
    /// An IPv6 address starting <c>fc</c> or <c>fd</c> (unique local) or in <c>fe80::/10</c> (link local, <c>fe80</c> to <c>febf</c>). It may follow a
    /// label and a colon (<c>ip:fd00::1</c>) but not start inside another address (<c>2001:db8:fd00::1</c>, <c>2001::fd00:1</c>).
    /// </summary>
    [GeneratedRegex(@"(?<![0-9A-Za-z.])(?<!\b[0-9A-Fa-f]{1,4}:)(?<!::)(?:fe[89ab][0-9a-f]|f[cd][0-9a-f]{2})(?::[0-9a-f]{0,4}){1,7}", Ci, TimeoutMilliseconds)]
    private static partial Regex InternalIpv6Pattern();

    /// <summary>A host ending <c>.local</c>, <c>.lan</c>, <c>.internal</c>, <c>.home</c>, <c>.home.arpa</c>, <c>.corp</c> or <c>.intranet</c> (as its last label).</summary>
    [GeneratedRegex(@"(?<=[A-Za-z0-9])\.(?:home\.arpa|local|lan|internal|home|corp|intranet)(?![A-Za-z0-9_-]|\.[A-Za-z0-9])", Ci, TimeoutMilliseconds)]
    private static partial Regex PrivateSuffixHostPattern();

    /// <summary>A single-label host in a URL (<c>http://nas:8080</c>); not <c>localhost</c>, not a dotted host.</summary>
    [GeneratedRegex(@"\b(?:https?|ftps?|sftp|ssh|smb|git|redis|rediss|wss?|rtsp|postgres(?:ql)?|mysql|mongodb|amqps?|ldaps?)://(?!localhost(?![A-Za-z0-9-]))[A-Za-z0-9][A-Za-z0-9-]*(?![A-Za-z0-9_-]|\.[A-Za-z0-9])", Ci, TimeoutMilliseconds)]
    private static partial Regex UrlSingleLabelHostPattern();

    /// <summary>A UNC path to a host: <c>\\nas\share</c>. Not the escaped <c>C:\\Users</c> of a settings file (no look-behind hit after a colon).</summary>
    [GeneratedRegex(@"(?<![\\\w:])\\\\[A-Za-z0-9][A-Za-z0-9-]*(?=\\)", Cs, TimeoutMilliseconds)]
    private static partial Regex UncHostPattern();

    /// <summary><c>user@host:</c> with a single-label host (the scp form).</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._-]+@(?!localhost(?![A-Za-z0-9-]))[A-Za-z0-9][A-Za-z0-9-]*:", Cs, TimeoutMilliseconds)]
    private static partial Regex UserAtHostColonPattern();

    /// <summary><c>ssh [options] user@host</c> with a single-label host. An option may hold an <c>@</c> (<c>-J jump@localhost</c>), so the real host behind it is still found.</summary>
    [GeneratedRegex(@"\bssh\s+(?:\S+\s+){0,20}?[A-Za-z0-9._-]+@(?!localhost(?![A-Za-z0-9-]))[A-Za-z0-9][A-Za-z0-9-]*(?![A-Za-z0-9_@-]|\.[A-Za-z0-9])", Ci, TimeoutMilliseconds)]
    private static partial Regex SshUserAtHostPattern();

    /// <summary>A GUID; a run of 24 or more hex digits; a run of 12 or more decimal digits.</summary>
    [GeneratedRegex(
        @"(?<![0-9A-Za-z])[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?![0-9A-Za-z])" +
        @"|(?<![0-9a-f])[0-9a-f]{24,}" +
        @"|(?<!\d)\d{12,}", Ci, TimeoutMilliseconds)]
    private static partial Regex IdPattern();

    private static readonly IReadOnlyList<(SpecificKind Kind, Regex Pattern)> Fixed =
    [
        (SpecificKind.HomePath, HomePathPattern()),
        (SpecificKind.Email, EmailPattern()),
        (SpecificKind.InternalAddress, InternalIpv4Pattern()),
        (SpecificKind.InternalAddress, InternalIpv6Pattern()),
        (SpecificKind.HostName, PrivateSuffixHostPattern()),
        (SpecificKind.HostName, UrlSingleLabelHostPattern()),
        (SpecificKind.HostName, UncHostPattern()),
        (SpecificKind.HostName, UserAtHostColonPattern()),
        (SpecificKind.HostName, SshUserAtHostPattern()),
        (SpecificKind.Id, IdPattern()),
    ];

    /// <summary>
    /// The whole table for a check: the patterns for the names of the people, then the fixed ones. A display name is looked for as
    /// the phrase (its words with any whitespace between them), in any case, and, when it has more than one, by each of its words of
    /// three or more characters written with a capital: <c>Test Tester</c> is found in <c>ask Test</c> and not in <c>test a restore</c>.
    /// A name that is also an ordinary word is still a false positive where a sentence starts with it. Each pattern has a match timeout.
    /// </summary>
    internal static IReadOnlyList<(SpecificKind Kind, Regex Pattern)> Patterns(IReadOnlyCollection<string> peopleNames)
    {
        var names = peopleNames.Select(n => Regex.Split(n ?? "", @"\s+").Where(w => w.Length > 0).ToList())
            .Where(words => string.Join(" ", words).Length >= MinNameChars).ToList();
        // Every whole name before any part of one, so what matched is shown as the longest there is.
        var forms = names.Select(words => string.Join(@"\s+", words.Select(Regex.Escape)))
            .Concat(names.Where(words => words.Count > 1).SelectMany(words => words).Where(w => w.Length >= MinNameChars).Select(Capital));
        var table = forms.Distinct(StringComparer.OrdinalIgnoreCase).Select(form => (SpecificKind.PersonName, NamePattern(form))).ToList();
        table.AddRange(Fixed);
        return table;
    }

    // A word whose first letter is a capital, the rest in any case.
    private static string Capital(string word) => $"(?-i:{Regex.Escape(char.ToUpperInvariant(word[0]).ToString())}){Regex.Escape(word[1..])}";

    /// <summary>A name (already escaped, words joined by <c>\s+</c>) as a whole word or phrase, ignoring case.</summary>
    internal static Regex NamePattern(string escapedName) =>
        new($@"(?<!\w){escapedName}(?!\w)", Ci, TimeSpan.FromMilliseconds(NameTimeoutMilliseconds));

    /// <summary>
    /// The specifics in a skill's text: one finding per (kind, place), ordered by place (ordinal) and then kind. A place is
    /// <c>name</c> (the skill's name, when given), <c>description</c>, <c>body</c>, <c>note</c> or a file's path (its path and its
    /// text are both checked, under that path). <paramref name="peopleNames"/> are the display names of the people whose private
    /// words must not travel (see <see cref="Patterns"/>; a name shorter than three characters is not looked for).
    /// </summary>
    public static IReadOnlyList<SpecificFinding> Check(
        string description, string body, string note, IReadOnlyList<SkillFile> files, IReadOnlyCollection<string> peopleNames, string name = "") =>
        Check(description, body, note, files, Patterns(peopleNames), name);

    /// <summary>
    /// The check against a given table of (kind, pattern). A pattern that times out counts as found for its kind; nothing throws.
    /// </summary>
    internal static IReadOnlyList<SpecificFinding> Check(
        string description, string body, string note, IReadOnlyList<SkillFile> files, IReadOnlyList<(SpecificKind Kind, Regex Pattern)> patterns,
        string name = "")
    {
        var findings = new List<SpecificFinding>();
        foreach (var (place, text) in Places(description, body, note, files, name))
        {
            var kinds = new HashSet<SpecificKind>();
            foreach (var (kind, pattern) in patterns)
            {
                if (kinds.Contains(kind)) continue;
                if (Found(pattern, text)) kinds.Add(kind);
            }
            findings.AddRange(kinds.Select(k => new SpecificFinding(k, place)));
        }

        return findings
            .OrderBy(f => f.Place, StringComparer.Ordinal)
            .ThenBy(f => f.Kind)
            .ToList();
    }

    /// <summary>
    /// What <see cref="Check(string, string, string, IReadOnlyList{SkillFile}, IReadOnlyCollection{string}, string)"/> finds, with the text
    /// found, for a person reading that content: at most <see cref="MaxMatches"/>, each text once per kind and place, cut to
    /// <see cref="MaxMatchChars"/> characters. Nothing stores it.
    /// </summary>
    public static IReadOnlyList<SpecificMatch> Matches(string description, string body, string note, IReadOnlyList<SkillFile> files,
        IReadOnlyCollection<string> peopleNames, string name)
    {
        var table = Patterns(peopleNames);
        var matches = new List<SpecificMatch>();
        foreach (var (place, text) in Places(description, body, note, files, name))
        {
            // A name's words inside the whole name already listed, or two patterns of a kind on the same text, are one match.
            var taken = new List<(SpecificKind Kind, int Start, int End)>();
            foreach (var (kind, pattern) in table)
            {
                try
                {
                    // So many of a pattern are looked at in one place and no more: a file may hold one address on every line.
                    var looks = 0;
                    for (var m = pattern.Match(text); m.Success && looks++ < MaxLooks; m = m.NextMatch())
                    {
                        var (start, end) = (m.Index, m.Index + m.Length);
                        if (taken.Any(t => t.Kind == kind && start < t.End && t.Start < end)) continue;
                        taken.Add((kind, start, end));
                        Add(new SpecificMatch(kind, place, m.Length <= MaxMatchChars ? m.Value : m.Value[..Meshstead.Tools.TextCuts.End(m.Value, MaxMatchChars - 1)] + "…"));
                        if (matches.Count == MaxMatches) return matches;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    Add(new SpecificMatch(kind, place, null));
                    if (matches.Count == MaxMatches) return matches;
                }
            }
        }
        return matches;

        void Add(SpecificMatch match)
        {
            if (!matches.Contains(match)) matches.Add(match);
        }
    }

    internal const int MaxMatches = 20;
    internal const int MaxMatchChars = 80;
    private const int MaxLooks = 50;

    private static IEnumerable<(string Place, string Text)> Places(string description, string body, string note, IReadOnlyList<SkillFile> files, string name) =>
        [("name", name), ("description", description), ("body", body), ("note", note), .. files.Select(f => (f.Path, f.Path + "\n" + f.Text))];


    private static bool Found(Regex pattern, string text)
    {
        try
        {
            return pattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail toward "stays in this conversation", and never let the check fail a write.
            return true;
        }
    }

    /// <summary>
    /// The kinds as a phrase for a person to read: <c>a home path, an email address and an id</c>. Each kind once, in the order given.
    /// </summary>
    public static string Words(IEnumerable<SpecificKind> kinds)
    {
        var words = kinds.Distinct().Select(Word).ToList();
        return words.Count switch
        {
            0 => "",
            1 => words[0],
            _ => string.Join(", ", words[..^1]) + " and " + words[^1],
        };
    }

    private static string Word(SpecificKind kind) => kind switch
    {
        SpecificKind.HomePath => "a home path",
        SpecificKind.PersonName => "a person's name",
        SpecificKind.Email => "an email address",
        SpecificKind.InternalAddress => "an internal address",
        SpecificKind.HostName => "a host name",
        SpecificKind.Id => "an id",
        _ => "a specific detail",
    };
}
