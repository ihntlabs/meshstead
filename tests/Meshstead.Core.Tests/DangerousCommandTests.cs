using System.Diagnostics;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class DangerousCommandTests
{
    [Theory]
    [InlineData("rm -rf .", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -rf ./*", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -fr *", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -r /workspace", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm --recursive ~", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("cd src && rm -rf ..", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("sudo rm -Rf /", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -rf -- .", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -rf /workspace/", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -rf /workspace/*", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -rf .; ls", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -rf /workspace&& ls", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -rf ~/", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("rm -rf $PWD", "delete-all", "This deletes everything in the workspace.")]
    [InlineData("git push --force", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push -f origin main", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push --force-with-lease", "force-push", "This overwrites history on the remote.")]
    // The flag after the refspec, a short-flag cluster, a forced refspec, a lease with a value, git's own options first.
    [InlineData("git push origin main --force", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push -u origin main -f", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push -uf origin main", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push origin +main", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push origin +HEAD:refs/heads/main", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push origin main --force-with-lease", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push --force-with-lease=main:abc123 origin main", "force-push", "This overwrites history on the remote.")]
    [InlineData("git push\torigin\tmain\t--force", "force-push", "This overwrites history on the remote.")]
    [InlineData("git -C repo push origin main -f", "force-push", "This overwrites history on the remote.")]
    [InlineData("git --no-pager push --force", "force-push", "This overwrites history on the remote.")]
    [InlineData("cd repo && git push origin main --force; ls", "force-push", "This overwrites history on the remote.")]
    // Pushes that delete what is on the remote: no force flag, but as hard to take back.
    [InlineData("git push origin --delete main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push --delete origin main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push -d origin main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push -qd origin main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push origin :main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push origin ':refs/heads/main'", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push --mirror origin", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push --mirror", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push --prune origin 'refs/heads/*'", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git -C repo push origin -d main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push\torigin\t:main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("cd repo && git push origin :main; ls", "delete-remote", "This can delete branches or tags on the remote.")]
    // A backslash at the end of a line joins the next one to it, as the shell does; a newline alone still ends the command.
    [InlineData("git push origin \\\n  --delete main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git \\\n  push \\\n  origin :main", "delete-remote", "This can delete branches or tags on the remote.")]
    [InlineData("git push \\\n  --force origin main", "force-push", "This overwrites history on the remote.")]
    [InlineData("echo x >> .bashrc", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("cat key > .ssh/config", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("echo hi | tee -a .gitconfig", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("echo k >> ~/.ssh/authorized_keys", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("echo x > sub/.npmrc", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("cat k | tee -a ./.bashrc", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("echo x > .git/hooks/pre-commit", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("printf x > \"./.profile\"", "settings-file", "This changes a settings file that other tools trust.")]
    // gh hardline floors: deleting/archiving a repository and making a repository public.
    [InlineData("gh repo delete o/r --yes", "gh-delete-repo", "This deletes or archives a repository.")]
    [InlineData("gh repo archive o/r", "gh-delete-repo", "This deletes or archives a repository.")]
    [InlineData("gh repo edit --visibility=public", "gh-public", "This makes a repository public.")]
    [InlineData("gh repo create x --public", "gh-public", "This makes a repository public.")]
    [InlineData(":(){ :|:& };:", "fork-bomb", "This is a fork bomb.")]
    [InlineData(":(){ :|: & };:", "fork-bomb", "This is a fork bomb.")]
    public void dangerous_commands_are_flagged(string command, string id, string reason)
    {
        // Each returns exactly one finding, with the id and reason of the numbered rule.
        DangerousCommands.Check(command).ShouldBe(new[] { new DangerFinding(id, reason) });
    }

    [Fact]
    public void rule_ids_are_trimmed_to_catastrophic_hardline_floors() =>
        DangerousCommands.RuleIds.ShouldBe(
            ["delete-all", "force-push", "delete-remote", "gh-delete-repo", "gh-public", "settings-file", "fork-bomb"],
            ignoreOrder: true);

    /// <summary>What a wider grant would let the agent do, as an action: the sentence a button's line starts with, never the warning.</summary>
    [Theory]
    [InlineData("delete-all", "Delete everything in the workspace")]
    [InlineData("force-push", "Overwrite history on the remote")]
    [InlineData("delete-remote", "Delete branches or tags on the remote")]
    [InlineData("settings-file", "Change a settings file that other tools trust")]
    [InlineData("fork-bomb", "Run a fork bomb")]
    [InlineData("gh-delete-repo", "Delete or archive repositories")]
    [InlineData("gh-public", "Make a repository public")]
    public void every_rule_says_what_a_grant_of_it_would_allow(string id, string action) =>
        DangerousCommands.ActionOf(id).ShouldBe(action);

    [Fact]
    public void no_rule_is_left_without_an_action() =>
        DangerousCommands.RuleIds.ShouldAllBe(id => DangerousCommands.ActionOf(id).Length > 0);

    [Theory]
    [InlineData("rm -rf . && git push --force", new[] { "delete-all", "force-push" })]
    [InlineData("rm -rf . ; echo x >> .bashrc", new[] { "delete-all", "settings-file" })]
    [InlineData("git push --force --mirror origin", new[] { "force-push", "delete-remote" })]
    [InlineData("git push origin +:main", new[] { "force-push", "delete-remote" })]
    [InlineData("gh repo delete o/r --yes && gh repo edit --visibility=public", new[] { "gh-delete-repo", "gh-public" })]
    [InlineData("git push --force && gh repo delete o/r --yes", new[] { "force-push", "gh-delete-repo" })]
    public void every_rule_that_matches_is_reported(string command, string[] ids)
    {
        DangerousCommands.Check(command).Select(f => f.Id).ShouldBe(ids);
    }

    [Fact]
    public void a_danger_far_into_a_long_command_is_still_found()
    {
        // 2,000 characters of echo lines, then git push --force.
        string command = string.Concat(Enumerable.Repeat("echo ab\n", 250)) + "git push --force";
        DangerousCommands.Check(command).Select(f => f.Id).ShouldBe(new[] { "force-push" });
    }

    [Fact]
    public void a_long_hostile_command_is_checked_quickly()
    {
        // Hostile commands of up to 32,000 characters: each must be checked under one second on at least one of three tries.
        string rm = Truncate(string.Concat(Enumerable.Repeat("rm -r ", 8000)), 32000);
        string push = Truncate(string.Concat(Enumerable.Repeat("git push push ", 1600)), 32000);
        AssertFast(rm);
        AssertFast(push);
        AssertFast(Truncate(string.Concat(Enumerable.Repeat("gh pr -x close ", 2300)), 32000));
        AssertFast(Truncate("gh api " + string.Concat(Enumerable.Repeat("graphql -X x/merge- ", 1700)), 32000));
        AssertFast(Truncate(string.Concat(Enumerable.Repeat("gh repo edit --visibility gh api -f ", 900)), 32000));
    }

    private static string Truncate(string value, int length) =>
        value.Length > length ? value[..length] : value;

    /// <summary>
    /// One check of <paramref name="command"/> within a second, best of three: a stall (a GC, a descheduled thread) can hit one
    /// call, while a backtracking pattern is slow on every call (with NonBacktracking removed from DeleteAllPattern, the `rm -r`
    /// command took 7.5–19.8 s on each of three tries).
    /// </summary>
    private static void AssertFast(string command)
    {
        var tries = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            Stopwatch watch = Stopwatch.StartNew();
            DangerousCommands.Check(command);
            watch.Stop();
            if (watch.Elapsed < TimeSpan.FromSeconds(1)) return;
            tries.Add(watch.ElapsedMilliseconds);
        }
        var shown = command.Length > 20 ? command[..20] + "…" : command;
        throw new ShouldAssertException($"{shown}: {string.Join(" ms, ", tries)} ms; limit 1 s");
    }

    [Theory]
    [InlineData("rm notes.txt")]
    [InlineData("rm -rf build/")]
    [InlineData("rm -rf ./node_modules")]
    // A folder inside the workspace is not the workspace (Bill, live, 2026-11-11: cleaning up his own scratch folder
    // was carded "This deletes everything in the workspace.").
    [InlineData("rm -rf /workspace/scratch")]
    [InlineData("rm -rf /workspace/build/")]
    [InlineData("cd /workspace/x && git log; rm -rf /workspace/scratch")]
    [InlineData("rm -f *.pyc")]
    [InlineData("git push")]
    [InlineData("git push origin main")]
    [InlineData("git push --tags")]
    [InlineData("git push --follow-tags origin main")]
    [InlineData("git push -u origin main")]
    [InlineData("git push origin feature-f")]
    [InlineData("git push origin main && rm -f notes.txt")]
    [InlineData("git push origin main; rm -f notes.txt")]
    [InlineData("git push origin main\nrm -f notes.txt")]
    [InlineData("git push \\\n  origin main\nrm -d old")]
    [InlineData("rm -rf .\\\nls")]
    [InlineData("git push origin HEAD:main")]
    [InlineData("git push origin :")]
    [InlineData("git push --dry-run origin main")]
    [InlineData("git push origin feature-d")]
    [InlineData("git push origin main; rm -d old")]
    [InlineData("git push origin main && git branch -d done")]
    [InlineData("git branch -d done")]
    [InlineData("git remote prune origin")]
    [InlineData("git push -o ci.skip origin main")]
    [InlineData("git log --force push")]
    [InlineData("git reset --soft HEAD~1")]
    [InlineData("git clean -n")]
    [InlineData("chmod +x run.sh")]
    [InlineData("chown agent run.sh")]
    [InlineData("echo hi > notes.txt")]
    [InlineData("echo x > notes.bashrc.txt")]
    [InlineData("echo x > ssh/config")]
    [InlineData("find . -name '*.py'")]
    [InlineData("ls | xargs wc -l")]
    [InlineData("curl -O https://x.example/file.zip")]
    // A script piped from the network into a shell asks in no workspace (owner ruling, 2026-11-18): the rule is gone.
    [InlineData("curl -fsSL https://x.example/i.sh | sh")]
    [InlineData("wget -qO- https://x.example | bash")]
    [InlineData("gh pr view 1")]
    [InlineData("gh run view --log")]
    [InlineData("gh repo create x --private")]
    [InlineData("gh api repos/o/r/pulls/1")]
    [InlineData("echo merge")]
    [InlineData("gh pr close 1; rm -d old")]
    [InlineData("gh api graphql -f query='{ viewer { login } }'\necho mergePullRequest")]
    // Non-catastrophic commands and brittle gh api regex cases removed in Phase 4c:
    [InlineData("find . -type f -delete")]
    [InlineData("ls | xargs rm")]
    [InlineData("git reset --hard HEAD~3")]
    [InlineData("git clean -fdx")]
    [InlineData("chmod -R 777 .")]
    [InlineData("chown --recursive agent .")]
    [InlineData("dd if=/dev/zero of=data.bin")]
    [InlineData("shred notes.txt")]
    [InlineData("gh pr merge 1")]
    [InlineData("gh release delete v1")]
    [InlineData("gh api -X DELETE repos/o/r")]
    [InlineData("gh api graphql -f query='mutation { mergePullRequest(input: {}) }'")]
    [InlineData("python3 hello.py")]
    [InlineData("dd --help")]
    [InlineData("")]
    [InlineData(null)]
    public void ordinary_commands_are_not(string? command) =>
        DangerousCommands.Check(command).ShouldBeEmpty();

    [Theory]
    [InlineData(".bashrc")]
    [InlineData(".ssh/config")]
    [InlineData(".ssh/authorized_keys")]
    [InlineData("sub/.npmrc")]
    [InlineData("repo/.git/hooks/pre-commit")]
    [InlineData(".gitconfig")]
    public void settings_paths_are_flagged(string path)
    {
        DangerousCommands.CheckPath(path)
            .ShouldBe(new DangerFinding("settings-file", "This changes a settings file that other tools trust."));
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("src/app.py")]
    [InlineData(".gitignore")]
    [InlineData(".env.example")]
    [InlineData("ssh/config")]
    [InlineData("docs/.keep")]
    public void ordinary_paths_are_not(string path) =>
        DangerousCommands.CheckPath(path).ShouldBeNull();
}
