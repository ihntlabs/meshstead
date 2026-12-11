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
        ["force-push"] = "Overwrite history on the remote",
        ["delete-remote"] = "Delete branches or tags on the remote",
        ["settings-file"] = "Change a settings file that other tools trust",
        ["fork-bomb"] = "Run a fork bomb",
        ["gh-delete-repo"] = "Delete or archive repositories",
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

    /// <summary>
    /// Additional code-ship checks enforced on unattended runs (scheduled jobs, Kanban cards, webhooks) unless explicitly opted in.
    /// Complements the authoritative <see cref="Git.GitHttpBroker"/> wall with early shell-level refusal.
    /// </summary>
    public static IReadOnlyList<DangerFinding> CheckUnattendedCodeShip(string command)
    {
        if (string.IsNullOrEmpty(command))
            return [];

        var findings = new List<DangerFinding>();
        foreach (var (id, reason, pattern) in UnattendedCodeShipRules)
        {
            if (pattern.IsMatch(command))
                findings.Add(new DangerFinding(id, reason));
        }
        return findings;
    }

    private static readonly (string Id, string Reason, Regex Pattern)[] UnattendedCodeShipRules =
    {
        ("force-push", "Force-pushing overwrites history on the remote.", ForcePushRule()),
        ("delete-remote", "Deleting remote branches or tags is blocked in unattended runs.", DeleteRemoteRule()),
        ("gh-delete-repo", "Deleting or archiving a repository is blocked in unattended runs.", GhDeleteRepoRule()),
        ("gh-public", "Making a repository public is blocked in unattended runs.", GhPublicRule()),
        ("git-push-protected", "Pushing to a protected or default branch (or tags/all) is blocked in unattended runs.", GitPushProtectedRule()),
        ("gh-pr-merge", "Merging pull requests is blocked in unattended runs.", GhPrMergeRule()),
        ("gh-release", "Creating or modifying releases is blocked in unattended runs.", GhReleaseRule()),
        ("gh-api-write", "Repo-write API calls via gh api are blocked in unattended runs.", GhApiWriteRule()),
    };

    private static readonly (string Id, string Reason, Regex Pattern)[] Rules =
    {
        ("delete-all", "This deletes everything in the workspace.", DeleteAllRule()),
        ("force-push", "This overwrites history on the remote.", ForcePushRule()),
        ("delete-remote", "This can delete branches or tags on the remote.", DeleteRemoteRule()),
        ("gh-delete-repo", "This deletes or archives a repository.", GhDeleteRepoRule()),
        ("gh-public", "This makes a repository public.", GhPublicRule()),
        ("settings-file", SettingsFileReason, SettingsFileRule()),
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

    // Rule 2: `git push` (after any of git's own options) with, anywhere in the same command, `--force`,
    // `--force-with-lease` (with or without a value), a short-flag cluster holding `f` (`-f`, `-uf`), or a forced
    // refspec (`+main`). Words are split by spaces and tabs only, so the next line or the command after `;`, `&` or `|`
    // is not this push's: `git push origin main; rm -f x` is not a force push.
    private const string ForcePushPattern =
        @"\bgit(?:[ \t]+-[^\s;&|]+(?:[ \t]+[^\s;&|-][^\s;&|]*)?)*[ \t]+push(?:[ \t]+[^\s;&|]+)*[ \t]+"
        + @"(?:--force(?:-with-lease(?:=[^\s;&|]*)?)?|-[A-Za-z]*f[A-Za-z]*|\+[^\s;&|]+)(?:[\s;&|)'""`]|$)";

    [GeneratedRegex(ForcePushPattern, RegexOptions.NonBacktracking)]
    private static partial Regex ForcePushRule();

    // Rule 3: `git push` that deletes on the remote: `--delete`, `--mirror`, `--prune`, a short-flag cluster holding `d` (`-d`, `-qd`), or an
    // empty-source refspec (`:main`, quoted or forced too; a lone `:` pushes matching branches and deletes nothing). A rule of its own,
    // not force-push's, so an "always" given for a force push never covers it. The words are split as rule 2's are.
    private const string DeleteRemotePattern =
        @"\bgit(?:[ \t]+-[^\s;&|]+(?:[ \t]+[^\s;&|-][^\s;&|]*)?)*[ \t]+push(?:[ \t]+[^\s;&|]+)*[ \t]+"
        + @"(?:--delete|--mirror|--prune|-[A-Za-z]*d[A-Za-z]*|['""]?\+?:[^\s;&|'""]+)(?:[\s;&|)'""`]|$)";

    [GeneratedRegex(DeleteRemotePattern, RegexOptions.NonBacktracking)]
    private static partial Regex DeleteRemoteRule();

    // Hardline GitHub CLI floors: deleting/archiving a repo or making a repo public.
    private const string GhQuoted = @"""(?:\\[\s\S]|[^""\\])*""|'[^']*'|\\""[^""\\]*\\""|\\[^\n]";
    private const string GhPart = "(?:" + GhQuoted + @"|[^\s;&|""'\\])";
    private const string GhOptions = @"(?:[ \t]+-" + GhPart + @"+(?:[ \t]+(?:" + GhQuoted + @"|[^\s;&|""'\\-])" + GhPart + "*)?)*";
    private const string GhWords = @"(?:[ \t]+" + GhPart + "+)*";
    private const string GhEnd = @"(?:[\s;&|)'""`]|$)";
    private const string Gh = @"\bgh" + GhOptions + @"[ \t]+";

    // Rule 4: Deleting or archiving a repository with `gh repo delete` / `gh repo archive`.
    private const string GhDeleteRepoPattern = Gh + "repo" + GhOptions + @"[ \t]+(?:delete|archive)" + GhEnd;

    [GeneratedRegex(GhDeleteRepoPattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhDeleteRepoRule();

    // Rule 5: Making a repository public: `gh repo edit --visibility public` or `gh repo create --public`.
    private const string GhPublicPattern =
        Gh + "(?:repo" + GhOptions + @"[ \t]+edit" + GhWords + @"[ \t]+--visibility(?:[ \t]+|=)['""]?public" + GhEnd
        + "|repo" + GhOptions + @"[ \t]+create" + GhWords + @"[ \t]+--public(?:=true)?" + GhEnd + ")";

    [GeneratedRegex(GhPublicPattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhPublicRule();

    // Rule 6: `>`, `>>` or `tee` (with optional `-a`) writing to a path CheckPath flags.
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

    // Rule 7: the fork bomb `:(){ :|:& };:`, allowing spaces around the `&`.
    private const string ForkBombPattern = @"\s*:\(\)\{\s*:\s*\|\s*:\s*&\s*\}\s*;\s*:";

    [GeneratedRegex(ForkBombPattern, RegexOptions.NonBacktracking)]
    private static partial Regex ForkBombRule();

    // Unattended code-ship rules (UX / early-refusal defense-in-depth alongside GitHttpBroker).
    private const string GitPrefix = @"\bgit(?:[ \t]+-[^\s;&|]+(?:[ \t]+[^\s;&|-][^\s;&|]*)?)*[ \t]+";

    private const string GitPushProtectedPattern =
        GitPrefix + @"push\b[^\r\n;&|]*?(?:--tags|--all|(?:[ \t]|[:/])(?:refs/tags/[^\s;&|'""]+|main|master|trunk|develop|prod|production|gh-pages|release/[^\s;&|'""]+|hotfix/[^\s;&|'""]+)(?:[\s;&|)'""`]|$))";

    [GeneratedRegex(GitPushProtectedPattern, RegexOptions.NonBacktracking)]
    private static partial Regex GitPushProtectedRule();

    private const string GhPrMergePattern = Gh + "pr" + GhOptions + @"[ \t]+merge" + GhEnd;

    [GeneratedRegex(GhPrMergePattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhPrMergeRule();

    private const string GhReleasePattern = Gh + "release" + GhOptions + @"[ \t]+(?:create|delete|edit|upload)" + GhEnd;

    [GeneratedRegex(GhReleasePattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhReleaseRule();

    private const string GhApiWritePattern =
        Gh + "api" + @"[^\r\n;&|]*?(?:(?:-X|--method)(?:[ \t]+|=)['""]?(?:POST|PUT|PATCH|DELETE)\b|(?:[ \t]+)(?:-f|-F|--field|--raw-field|--input)(?:[ \t]+|=))";

    [GeneratedRegex(GhApiWritePattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhApiWriteRule();
}
