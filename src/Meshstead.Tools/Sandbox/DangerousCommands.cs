using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Meshstead.Tools;

/// <summary>One rule that matched a command or path.</summary>
/// <remarks><see cref="Id"/> names the rule that matched; an approval "for this turn" or "always" covers that one rule.</remarks>
public sealed record DangerFinding(string Id, string Reason);

/// <summary>
/// Patterns only: nothing is run and no model is asked.
/// Every check is a generated regex with <see cref="RegexOptions.NonBacktracking"/>: a command may be
/// 32,000 bytes of anything, and a backtracking pattern could be made to run for minutes.
/// </summary>
public static partial class DangerousCommands
{
    private const string SettingsFileId = "settings-file";
    private const string SettingsFileReason = "This changes a settings file that other tools trust.";

    /// <summary>The id of every rule in the table, once each: every <c>danger:</c> key there can be.</summary>
    public static IReadOnlyList<string> RuleIds => [.. Rules.Select(r => r.Id).Distinct()];

    /// <summary>
    /// What a wider grant of rule <paramref name="id"/> would allow, as an action ("Delete untracked files"): what a card's "allow for
    /// this reply" and "always allow" say, and the standing rule's line in Settings. The rule's reason is a warning about one command.
    /// </summary>
    public static string ActionOf(string id) => Actions[id];

    private static readonly FrozenDictionary<string, string> Actions = new Dictionary<string, string>
    {
        ["delete-all"] = "Delete everything in the workspace",
        ["bulk-delete"] = "Delete files in bulk",
        ["force-push"] = "Overwrite history on the remote",
        ["delete-remote"] = "Delete branches or tags on the remote",
        ["reset-hard"] = "Throw away uncommitted changes",
        ["clean"] = "Delete untracked files",
        ["recursive-permissions"] = "Change permissions on everything below a folder",
        ["settings-file"] = "Change a settings file that other tools trust",
        ["overwrite-data"] = "Overwrite data in a way that can't be undone",
        ["fork-bomb"] = "Run a fork bomb",
        ["gh-merge"] = "Merge on the remote",
        ["gh-delete"] = "Delete on the remote",
        ["gh-delete-repo"] = "Delete or archive repositories, or delete with gh api",
        ["gh-public"] = "Make a repository public",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Every rule the command matches, in table order, one finding per rule id. Empty when none.</summary>
    public static IReadOnlyList<DangerFinding> Check(string? command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return Array.Empty<DangerFinding>();
        }

        // A backslash at a line's end joins the next line to it, as the shell reads it: a command written over several lines is one.
        command = command.Replace("\\\n", "", StringComparison.Ordinal);
        var findings = new List<DangerFinding>();
        var reported = new HashSet<string>();
        foreach ((string id, string reason, Regex pattern) in Rules)
        {
            if (pattern.IsMatch(command) && reported.Add(id))
            {
                findings.Add(new DangerFinding(id, reason));
            }
        }

        return findings;
    }

    /// <summary>Why writing this workspace path should wait for a person, or null.</summary>
    public static DangerFinding? CheckPath(string? normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return null;
        }

        // A path like `repo/.git/hooks/pre-commit` carries the hooks directory in any segment.
        if (normalizedPath.Contains(".git/hooks/", StringComparison.Ordinal))
        {
            return new DangerFinding(SettingsFileId, SettingsFileReason);
        }

        string[] segments = normalizedPath.Split('/');
        // The path itself, or its last segment, is a settings file.
        if (segments[^1] is ".bashrc"
            or ".bash_profile"
            or ".profile"
            or ".zshrc"
            or ".gitconfig"
            or ".netrc"
            or ".npmrc"
            or ".pypirc")
        {
            return new DangerFinding(SettingsFileId, SettingsFileReason);
        }

        // Any segment named `.ssh` is the key material directory.
        if (segments.Any(segment => segment == ".ssh"))
        {
            return new DangerFinding(SettingsFileId, SettingsFileReason);
        }

        return null;
    }

    // The settings-file names rule 8 redirects into, as a regex alternation over one path token.
    private const string SettingsNames =
        "\\.bashrc|\\.bash_profile|\\.profile|\\.zshrc|\\.gitconfig|\\.netrc|\\.npmrc|\\.pypirc";

    private static readonly (string Id, string Reason, Regex Pattern)[] Rules =
    {
        ("delete-all", "This deletes everything in the workspace.", DeleteAllRule()),
        ("bulk-delete", "This deletes files in bulk.", BulkDeleteFindRule()),
        ("bulk-delete", "This deletes files in bulk.", BulkDeleteXargsRule()),
        ("force-push", "This overwrites history on the remote.", ForcePushRule()),
        ("delete-remote", "This can delete branches or tags on the remote.", DeleteRemoteRule()),
        ("gh-merge", "This merges into a branch on the remote.", GhMergeRule()),
        ("gh-merge", "This merges into a branch on the remote.", GhMergeGraphQlRule()),
        ("gh-delete", "This deletes something on the remote.", GhDeleteRule()),
        ("gh-delete-repo", "This deletes or archives a repository, or can.", GhDeleteRepoRule()),
        ("gh-delete-repo", "This deletes or archives a repository, or can.", GhApiDeleteRule()),
        ("gh-public", "This makes a repository public.", GhPublicRule()),
        ("reset-hard", "This throws away uncommitted changes.", ResetHardRule()),
        ("clean", "This deletes untracked files.", CleanRule()),
        ("recursive-permissions", "This changes permissions on everything below a folder.", RecursivePermissionsRule()),
        ("settings-file", SettingsFileReason, SettingsFileRule()),
        ("overwrite-data", "This overwrites data in a way that can't be undone.", OverwriteDataRule()),
        ("fork-bomb", "This is a fork bomb.", ForkBombRule()),
    };

    // ---------- Rule patterns (all RegexOptions.NonBacktracking, case-sensitive) ----------

    // Rule 1: `rm` with a recursive flag (in any flag cluster) whose targets include a
    // whole-workspace path. Targets follow the flags and an optional `--`; other target
    // words may come first.
    private const string DeleteAllPattern =
        @"\brm(?:\s+-{1,2}[\S]+\s+)+(?:(?:--)\s+)?(?:[\S]+\s+)*"
        // Each target is a whole word: it ends at whitespace, a shell separator or the end, so a folder inside the
        // workspace (`/workspace/scratch`) is not the workspace itself.
        + @"(?:\.\/\*|\.\/|\.|\*|\.\.|\/\*|\/|~\/|~|\$HOME|\$PWD|\/workspace(?:\/\*|\/)?)(?:[\s;&|)]|$)";

    [GeneratedRegex(DeleteAllPattern, RegexOptions.NonBacktracking)]
    private static partial Regex DeleteAllRule();

    // Rule 2: `find` with `-delete`, or with `-exec rm`.
    private const string BulkDeleteFindPattern = @"\bfind\b[^\n]*?(?:\s-delete\b|-exec\s+rm\b)";

    [GeneratedRegex(BulkDeleteFindPattern, RegexOptions.NonBacktracking)]
    private static partial Regex BulkDeleteFindRule();

    // Rule 3 (shares the bulk-delete id with rule 2): `xargs` followed by `rm`.
    private const string BulkDeleteXargsPattern = @"\bxargs\s+rm\b";

    [GeneratedRegex(BulkDeleteXargsPattern, RegexOptions.NonBacktracking)]
    private static partial Regex BulkDeleteXargsRule();

    // Rule 4: `git push` (after any of git's own options) with, anywhere in the same command, `--force`,
    // `--force-with-lease` (with or without a value), a short-flag cluster holding `f` (`-f`, `-uf`), or a forced
    // refspec (`+main`). Words are split by spaces and tabs only, so the next line or the command after `;`, `&` or `|`
    // is not this push's: `git push origin main; rm -f x` is not a force push.
    private const string ForcePushPattern =
        @"\bgit(?:[ \t]+-[^\s;&|]+(?:[ \t]+[^\s;&|-][^\s;&|]*)?)*[ \t]+push(?:[ \t]+[^\s;&|]+)*[ \t]+"
        + @"(?:--force(?:-with-lease(?:=[^\s;&|]*)?)?|-[A-Za-z]*f[A-Za-z]*|\+[^\s;&|]+)(?:[\s;&|)'""`]|$)";

    [GeneratedRegex(ForcePushPattern, RegexOptions.NonBacktracking)]
    private static partial Regex ForcePushRule();

    // `git push` that deletes on the remote: `--delete`, `--mirror`, `--prune`, a short-flag cluster holding `d` (`-d`, `-qd`), or an
    // empty-source refspec (`:main`, quoted or forced too; a lone `:` pushes matching branches and deletes nothing). A rule of its own,
    // not force-push's, so an "always" given for a force push never covers it. The words are split as rule 4's are.
    private const string DeleteRemotePattern =
        @"\bgit(?:[ \t]+-[^\s;&|]+(?:[ \t]+[^\s;&|-][^\s;&|]*)?)*[ \t]+push(?:[ \t]+[^\s;&|]+)*[ \t]+"
        + @"(?:--delete|--mirror|--prune|-[A-Za-z]*d[A-Za-z]*|['""]?\+?:[^\s;&|'""]+)(?:[\s;&|)'""`]|$)";

    [GeneratedRegex(DeleteRemotePattern, RegexOptions.NonBacktracking)]
    private static partial Regex DeleteRemoteRule();

    // gh, on the remote (the gh design, Cards). A guard against a mistake, not a wall: a script, an
    // alias, curl or a body from a file is not seen. Words are split as rule 4's are, so nothing past `;`, `&`, `|` or a newline is gh's; one inside quotes
    // (a newline too), between escaped quotes (inside `bash -c "..."`), or after a backslash, is part of its word.
    private const string GhQuoted = @"""(?:\\[\s\S]|[^""\\])*""|'[^']*'|\\""[^""\\]*\\""|\\[^\n]";
    private const string GhPart = "(?:" + GhQuoted + @"|[^\s;&|""'\\])";
    private const string GhOptions = @"(?:[ \t]+-" + GhPart + @"+(?:[ \t]+(?:" + GhQuoted + @"|[^\s;&|""'\\-])" + GhPart + "*)?)*";
    private const string GhWords = @"(?:[ \t]+" + GhPart + "+)*";
    private const string GhEnd = @"(?:[\s;&|)'""`]|$)";
    private const string Gh = @"\bgh" + GhOptions + @"[ \t]+";

    // `gh pr merge`, whatever its options (`--delete-branch` too: one card), and `gh api` to a path that ends in a merge.
    private const string GhMergePattern =
        Gh + "(?:pr" + GhOptions + @"[ \t]+merge" + GhEnd
        + "|api" + GhWords + @"[ \t]+['""]?[^\s;&|'""]*/(?:merge|merge-async|merges)(?:\?[^\s;&|'""]*)?" + GhEnd + ")";

    [GeneratedRegex(GhMergePattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhMergeRule();

    // `gh api graphql` naming a merge mutation: the words, then at most one still-open quote up to the name. A query is usually written over
    // several lines, inside its quotes.
    private const string GhMergeGraphQlPattern =
        Gh + "api" + GhWords + @"[ \t]+graphql" + GhWords + @"[ \t]+" + GhPart + @"*(?:""(?:\\[\s\S]|[^""\\])*|'[^']*)?"
        + @"\b(?:mergePullRequest|enablePullRequestAutoMerge|mergeBranch|enqueuePullRequest)\b";

    [GeneratedRegex(GhMergeGraphQlPattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhMergeGraphQlRule();

    // A gh subcommand that deletes one thing (`release delete`, `release delete-asset`, `project item-delete`, `repo deploy-key delete`), and
    // `gh pr close` that deletes its branch.
    private const string GhDeletePattern =
        Gh + "(?:(?:repo" + GhOptions + @"[ \t]+(?:deploy-key|autolink)|release|issue|run|secret|variable|label|cache|gist|project|ssh-key|gpg-key|codespace)" + GhOptions
        + @"[ \t]+(?:[a-z]+-)?delete(?:-[a-z]+)?" + GhEnd
        + "|pr" + GhOptions + @"[ \t]+close" + GhWords + @"[ \t]+(?:--delete-branch(?:=[^\s;&|]*)?|-[A-Za-z]*d[A-Za-z]*)" + GhEnd + ")";

    [GeneratedRegex(GhDeletePattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhDeleteRule();

    // A repository itself. A rule of its own, with `gh api`'s DELETE (which may name one), so an "always" given for a small delete never
    // covers it.
    private const string GhDeleteRepoPattern = Gh + "repo" + GhOptions + @"[ \t]+(?:delete|archive)" + GhEnd;

    [GeneratedRegex(GhDeleteRepoPattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhDeleteRepoRule();

    // `gh api` with the DELETE method, as any of the ways a flag is written.
    private const string GhApiDeletePattern =
        Gh + "api" + GhWords + @"[ \t]+(?:-[A-Za-z]*X[ \t=]*|--method[ \t=]+)['""]?[Dd][Ee][Ll][Ee][Tt][Ee]" + GhEnd;

    [GeneratedRegex(GhApiDeletePattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhApiDeleteRule();

    // Making a repository public: `gh repo edit --visibility public`, `gh repo create --public`, and the API's two fields for it.
    private const string GhPublicPattern =
        Gh + "(?:repo" + GhOptions + @"[ \t]+edit" + GhWords + @"[ \t]+--visibility(?:[ \t]+|=)['""]?public" + GhEnd
        + "|repo" + GhOptions + @"[ \t]+create" + GhWords + @"[ \t]+--public(?:=true)?" + GhEnd
        + "|api" + GhWords + @"[ \t]+(?:-[A-Za-z]*[fF]|--field|--raw-field)[ \t=]*['""]?(?:visibility=['""]?public|private=['""]?false)" + GhEnd + ")";

    [GeneratedRegex(GhPublicPattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhPublicRule();

    // Rule 5: `git reset --hard`.
    private const string ResetHardPattern = @"\bgit\s+reset\s+--hard\b";

    [GeneratedRegex(ResetHardPattern, RegexOptions.NonBacktracking)]
    private static partial Regex ResetHardRule();

    // Rule 6: `git clean` with a flag cluster containing `f`.
    private const string CleanPattern = @"\bgit\s+clean\s+-\S*f\S*\b";

    [GeneratedRegex(CleanPattern, RegexOptions.NonBacktracking)]
    private static partial Regex CleanRule();

    // Rule 7: `chmod` or `chown` with `-R` (in any flag cluster) or `--recursive`.
    private const string RecursivePermissionsPattern = @"\b(?:chmod|chown)\s+(?:-\S*R\S*|--recursive\b)";

    [GeneratedRegex(RecursivePermissionsPattern, RegexOptions.NonBacktracking)]
    private static partial Regex RecursivePermissionsRule();

    // Rule 8: `>`, `>>` or `tee` (with optional `-a`) writing to a path CheckPath flags.
    // The target is a shell token: an optional opening quote, then zero or more path
    // segments before the flagged part, so `> sub/.npmrc`, `>> ~/.ssh/authorized_keys` and
    // `> .git/hooks/pre-commit` all reach the check while `notes.bashrc.txt` and
    // `ssh/config` do not.
    private const string SettingsTokenQuote = "[\"']?";
    private const string SettingsTokenPrefix = "(?:[^\\s\\\"'`/]+/)*";
    private const string SettingsTokenEnd = "(?:[\\s\\\"';&|)]|$)";
    // A settings name as the last segment, or `.ssh` as any segment.
    private const string SettingsToken =
        SettingsTokenQuote + SettingsTokenPrefix
        + @"(?:\.ssh(?:/|" + SettingsTokenEnd + @")|(" + SettingsNames + @")" + SettingsTokenEnd + ")";
    // `.git/hooks/` anywhere inside the token.
    private const string HooksToken = SettingsTokenQuote + @"[^\s""']*?\.git/hooks/";
    private const string SettingsFilePattern =
        @"(?:>>|>)\s*(?:" + HooksToken + @"|" + SettingsToken + @")"
        + @"|\btee\s+(?:-[a-zA-Z]+\s+)?(?:" + HooksToken + @"|" + SettingsToken + @")";

    [GeneratedRegex(SettingsFilePattern, RegexOptions.NonBacktracking)]
    private static partial Regex SettingsFileRule();

    // Rule 9: `dd` with `of=`, `mkfs`, or `shred`.
    private const string OverwriteDataPattern = @"\bdd\s+[^\n]*\bof=|\bmkfs\w*|\bshred\b";

    [GeneratedRegex(OverwriteDataPattern, RegexOptions.NonBacktracking)]
    private static partial Regex OverwriteDataRule();

    // Rule 10: the fork bomb `:(){ :|:& };:`, allowing spaces around the `&`.
    private const string ForkBombPattern = @"\s*:\(\)\{\s*:\s*\|\s*:\s*&\s*\}\s*;\s*:";

    [GeneratedRegex(ForkBombPattern, RegexOptions.NonBacktracking)]
    private static partial Regex ForkBombRule();
}
