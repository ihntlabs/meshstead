using System.Text.RegularExpressions;

namespace Meshstead.Skills;

/// <summary>
/// The specifics check: finds the things in a skill that belong to one conversation (a home path, a person's name, an email
/// address, an internal address, a host name, an id) and says which kind and where, never the text found.
/// </summary>
/// <remarks>
/// Every pattern has a match timeout. A pattern that hits it counts as <b>found</b> for its kind at that place (the fail-closed
/// direction: the skill stays in this conversation) and never throws out of <see cref="Check(string, string, string, IReadOnlyList{SkillFile}, IReadOnlyCollection{string})"/>,
/// so a write is never failed by the check. The patterns are written to be linear in the length of the text: each one that can
/// start inside a run of its own characters first requires the start of that run (a look-behind), so a long run is scanned once.
/// </remarks>
public static partial class SkillSpecifics
{
    /// <summary>The longest one pattern may spend on one text before it counts as found.</summary>
    internal const int TimeoutMilliseconds = 500;

    /// <summary>A person's name shorter than this is not looked for (too many ordinary words).</summary>
    internal const int MinNameChars = 3;

    private const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const RegexOptions Cs = RegexOptions.CultureInvariant;

    // ---- the fixed patterns (the person-name patterns depend on who is in the org, see Patterns) ----

    /// <summary>/home/&lt;name&gt;, /Users/&lt;name&gt;, C:\Users\&lt;name&gt; (any drive), /root/.</summary>
    [GeneratedRegex(@"/home/[A-Za-z0-9_][A-Za-z0-9._-]*|/Users/[A-Za-z0-9_][A-Za-z0-9._-]*|[A-Za-z]:\\Users\\[A-Za-z0-9_][^\s\\/]*|/root/", Ci, TimeoutMilliseconds)]
    private static partial Regex HomePathPattern();

    /// <summary>local@domain.tld. The look-behind keeps a long run of local-part characters from being rescanned from every position.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}", Cs, TimeoutMilliseconds)]
    private static partial Regex EmailPattern();

    /// <summary>10/8, 172.16/12, 192.168/16, 100.64/10 and 169.254/16; not 127.0.0.1, not a longer dotted number.</summary>
    [GeneratedRegex(
        @"(?<![\d.])(?:" +
        @"10(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}" +
        @"|172\.(?:1[6-9]|2\d|3[01])(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){2}" +
        @"|192\.168(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){2}" +
        @"|100\.(?:6[4-9]|[7-9]\d|1[01]\d|12[0-7])(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){2}" +
        @"|169\.254(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){2}" +
        @")(?!\d|\.\d)", Cs, TimeoutMilliseconds)]
    private static partial Regex InternalIpv4Pattern();

    /// <summary>An IPv6 address starting <c>fc</c>, <c>fd</c> (unique local) or <c>fe80:</c> (link local).</summary>
    [GeneratedRegex(@"(?<![0-9A-Za-z:.])(?:fe80|f[cd][0-9a-f]{2})(?::[0-9a-f]{0,4}){1,7}", Ci, TimeoutMilliseconds)]
    private static partial Regex InternalIpv6Pattern();

    /// <summary>A host ending <c>.local</c>, <c>.lan</c>, <c>.internal</c>, <c>.home</c>, <c>.home.arpa</c>, <c>.corp</c> or <c>.intranet</c> (as its last label).</summary>
    [GeneratedRegex(@"(?<=[A-Za-z0-9])\.(?:home\.arpa|local|lan|internal|home|corp|intranet)(?![A-Za-z0-9_-]|\.[A-Za-z0-9])", Ci, TimeoutMilliseconds)]
    private static partial Regex PrivateSuffixHostPattern();

    /// <summary>A single-label host in a URL (<c>http://nas:8080</c>); not <c>localhost</c>, not a dotted host.</summary>
    [GeneratedRegex(@"\b(?:https?|ftps?|sftp|ssh|smb|git)://(?!localhost(?![A-Za-z0-9-]))[A-Za-z0-9][A-Za-z0-9-]*(?![A-Za-z0-9_-]|\.[A-Za-z0-9])", Ci, TimeoutMilliseconds)]
    private static partial Regex UrlSingleLabelHostPattern();

    /// <summary><c>user@host:</c> with a single-label host (the scp form).</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._-]+@[A-Za-z0-9][A-Za-z0-9-]*:", Cs, TimeoutMilliseconds)]
    private static partial Regex UserAtHostColonPattern();

    /// <summary><c>ssh [options] user@host</c> with a single-label host.</summary>
    [GeneratedRegex(@"\bssh\s+(?:[^\s@]+\s+){0,8}?[A-Za-z0-9._-]+@[A-Za-z0-9][A-Za-z0-9-]*(?![A-Za-z0-9_@-]|\.[A-Za-z0-9])", Ci, TimeoutMilliseconds)]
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
        (SpecificKind.HostName, UserAtHostColonPattern()),
        (SpecificKind.HostName, SshUserAtHostPattern()),
        (SpecificKind.Id, IdPattern()),
    ];

    /// <summary>The whole table for a check: one pattern per usable name of a person, then the fixed ones. Each has a match timeout.</summary>
    internal static IReadOnlyList<(SpecificKind Kind, Regex Pattern)> Patterns(IReadOnlyCollection<string> peopleNames)
    {
        var table = new List<(SpecificKind, Regex)>();
        foreach (var name in peopleNames.Select(n => n?.Trim() ?? "").Where(n => n.Length >= MinNameChars).Distinct(StringComparer.OrdinalIgnoreCase))
            table.Add((SpecificKind.PersonName, NamePattern(name)));
        table.AddRange(Fixed);
        return table;
    }

    /// <summary>The name as a whole word, ignoring case. A name never reaches the regex engine as syntax.</summary>
    internal static Regex NamePattern(string name) =>
        new($@"(?<!\w){Regex.Escape(name)}(?!\w)", Ci, TimeSpan.FromMilliseconds(TimeoutMilliseconds));

    /// <summary>
    /// The specifics in a skill's text: one finding per (kind, place), ordered by place (ordinal) and then kind. A place is
    /// <c>body</c>, <c>note</c>, <c>description</c> or a file's path. <paramref name="peopleNames"/> are the names of the people
    /// whose private words must not travel (a name shorter than three characters is not looked for).
    /// </summary>
    public static IReadOnlyList<SpecificFinding> Check(
        string description, string body, string note, IReadOnlyList<SkillFile> files, IReadOnlyCollection<string> peopleNames) =>
        Check(description, body, note, files, Patterns(peopleNames));

    /// <summary>The check against a given table of (kind, pattern). A pattern that times out counts as found for its kind; nothing throws.</summary>
    internal static IReadOnlyList<SpecificFinding> Check(
        string description, string body, string note, IReadOnlyList<SkillFile> files, IReadOnlyList<(SpecificKind Kind, Regex Pattern)> patterns)
    {
        var places = new List<(string Place, string Text)>
        {
            ("description", description),
            ("body", body),
            ("note", note),
        };
        foreach (var file in files) places.Add((file.Path, file.Text));

        var findings = new List<SpecificFinding>();
        foreach (var (place, text) in places)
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
