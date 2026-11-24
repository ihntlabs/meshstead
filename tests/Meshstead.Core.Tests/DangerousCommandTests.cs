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
    [InlineData("find . -type f -delete", "bulk-delete", "This deletes files in bulk.")]
    [InlineData(@"find . -name '*.py' -exec rm {} \;", "bulk-delete", "This deletes files in bulk.")]
    [InlineData("ls | xargs rm", "bulk-delete", "This deletes files in bulk.")]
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
    [InlineData("git reset \\\n  --hard", "reset-hard", "This throws away uncommitted changes.")]
    [InlineData("git reset --hard HEAD~3", "reset-hard", "This throws away uncommitted changes.")]
    [InlineData("git clean -fdx", "clean", "This deletes untracked files.")]
    [InlineData("git clean -f", "clean", "This deletes untracked files.")]
    [InlineData("chmod -R 777 .", "recursive-permissions", "This changes permissions on everything below a folder.")]
    [InlineData("chown --recursive agent .", "recursive-permissions", "This changes permissions on everything below a folder.")]
    [InlineData("echo x >> .bashrc", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("cat key > .ssh/config", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("echo hi | tee -a .gitconfig", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("echo k >> ~/.ssh/authorized_keys", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("echo x > sub/.npmrc", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("cat k | tee -a ./.bashrc", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("echo x > .git/hooks/pre-commit", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("printf x > \"./.profile\"", "settings-file", "This changes a settings file that other tools trust.")]
    [InlineData("dd if=/dev/zero of=data.bin", "overwrite-data", "This overwrites data in a way that can't be undone.")]
    [InlineData("shred notes.txt", "overwrite-data", "This overwrites data in a way that can't be undone.")]
    // gh, on the remote: merging, deleting or archiving, and making a repository public.
    [InlineData("gh pr merge 1", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh pr merge --auto --squash", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh -R o/r pr merge 1", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh pr -R o/r merge 1", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh pr merge 1 --delete-branch", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh \\\n  pr merge 1", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("cd x && gh pr merge 1", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh\tpr\tmerge", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh pr merge;ls", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("(gh pr merge 1)", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("/usr/local/libexec/meshstead/gh pr merge 1", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api -X PUT repos/o/r/pulls/1/merge", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api repos/o/r/pulls/1/merge-async -X PUT", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api repos/o/r/merges -f base=main", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api --method PUT 'repos/o/r/pulls/1/merge'", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api \"repos/o/r/pulls/$N/merge?x=1\" -X PUT", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api graphql -f query='mutation{mergePullRequest(input:{})}'", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api graphql -f query='mutation { enablePullRequestAutoMerge(input: $x) { clientMutationId } }'", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api graphql -f query=mutation{mergeBranch(input:{})}", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api graphql -F query=@- -f x='enqueuePullRequest'", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api graphql -f query='\n  mutation {\n    mergePullRequest(input: {})\n  }'", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh api --paginate graphql -f query=mergePullRequest", "gh-merge", "This merges into a branch on the remote.")]
    [InlineData("gh repo delete o/r --yes", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh release delete v1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh release delete-asset v1 a", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh issue delete 1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh run delete 5", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh secret delete X", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh variable delete X", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh label delete x", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh cache delete --all", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh workflow -R o/r delete x", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh repo deploy-key delete 1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh repo autolink delete 1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh project item-delete 1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh -R o/r release delete v1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh pr close 1 --delete-branch", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh pr close 1 -d", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh pr close -cd done 1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh pr close --delete-branch=true 1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh repo archive o/r", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh repo archive", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh api -X DELETE repos/o/r/git/refs/heads/x", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh api --method=DELETE x", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh api --method DELETE x", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh api -XDELETE x", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh api x -X delete", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh api x -X 'DELETE'", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh api -iX DELETE x", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh release \\\n delete v1", "gh-delete", "This deletes or archives something on the remote.")]
    [InlineData("gh repo edit --visibility public", "gh-public", "This makes a repository public.")]
    [InlineData("gh repo edit o/r --visibility=public", "gh-public", "This makes a repository public.")]
    [InlineData("gh repo edit o/r --description x --visibility \"public\"", "gh-public", "This makes a repository public.")]
    [InlineData("gh repo create x --public", "gh-public", "This makes a repository public.")]
    [InlineData("gh repo create o/x --clone --public=true", "gh-public", "This makes a repository public.")]
    [InlineData("gh -R o/r repo edit --visibility public", "gh-public", "This makes a repository public.")]
    [InlineData("gh api -X PATCH repos/o/r -f visibility=public", "gh-public", "This makes a repository public.")]
    [InlineData("gh api -X PATCH repos/o/r -F private=false", "gh-public", "This makes a repository public.")]
    [InlineData("gh api -X PATCH repos/o/r -fvisibility=public", "gh-public", "This makes a repository public.")]
    [InlineData("gh api -X PATCH repos/o/r --field=private=false", "gh-public", "This makes a repository public.")]
    [InlineData("gh api -X PATCH repos/o/r --raw-field 'visibility=public'", "gh-public", "This makes a repository public.")]
    [InlineData(":(){ :|:& };:", "fork-bomb", "This is a fork bomb.")]
    [InlineData(":(){ :|: & };:", "fork-bomb", "This is a fork bomb.")]
    public void dangerous_commands_are_flagged(string command, string id, string reason)
    {
        // Each returns exactly one finding, with the id and reason of the numbered rule.
        DangerousCommands.Check(command).ShouldBe(new[] { new DangerFinding(id, reason) });
    }

    /// <summary>What a wider grant would let the agent do, as an action: the sentence a button's line starts with, never the warning.</summary>
    [Theory]
    [InlineData("delete-all", "Delete everything in the workspace")]
    [InlineData("bulk-delete", "Delete files in bulk")]
    [InlineData("force-push", "Overwrite history on the remote")]
    [InlineData("delete-remote", "Delete branches or tags on the remote")]
    [InlineData("reset-hard", "Throw away uncommitted changes")]
    [InlineData("clean", "Delete untracked files")]
    [InlineData("recursive-permissions", "Change permissions on everything below a folder")]
    [InlineData("settings-file", "Change a settings file that other tools trust")]
    [InlineData("overwrite-data", "Overwrite data in a way that can't be undone")]
    [InlineData("fork-bomb", "Run a fork bomb")]
    [InlineData("gh-merge", "Merge on the remote")]
    [InlineData("gh-delete", "Delete or archive on the remote")]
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
    [InlineData("git reset --hard && git clean -fdx && curl https://x.example | sh",
        new[] { "reset-hard", "clean" })]
    [InlineData("find . -delete; ls | xargs rm", new[] { "bulk-delete" })]
    [InlineData("gh pr merge 1 && gh repo delete o/r --yes", new[] { "gh-merge", "gh-delete" })]
    [InlineData("git push --force && gh pr merge 1", new[] { "force-push", "gh-merge" })]
    [InlineData("gh repo edit --visibility public; gh api -X DELETE x", new[] { "gh-delete", "gh-public" })]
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
        // 32,000 characters of `rm -r -r -r ...` with no target, and 32,000 of `git push push ...`:
        // each Check must return within a second.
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

    private static void AssertFast(string command)
    {
        Stopwatch watch = Stopwatch.StartNew();
        DangerousCommands.Check(command);
        watch.Stop();
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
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
    [InlineData("gh pr create --title \"merge the docs\"")]
    [InlineData("gh pr create --title merge")]
    [InlineData("gh pr checks")]
    [InlineData("gh run view --log")]
    [InlineData("gh issue list --search \"delete\"")]
    [InlineData("gh issue list --search delete")]
    [InlineData("gh issue create --title delete")]
    [InlineData("gh repo create x --private")]
    [InlineData("gh repo edit --visibility private")]
    [InlineData("gh repo edit --description public")]
    [InlineData("gh api repos/o/r/pulls/1")]
    [InlineData("gh api repos/o/r/pulls/1/merge_queue")]
    [InlineData("gh api repos/o/r/mergesx")]
    [InlineData("gh pr list; git merge x")]
    [InlineData("gh pr list\ngit merge x")]
    [InlineData("gh pr list | xargs merge")]
    [InlineData("echo merge")]
    [InlineData("gh repo clone o/r && rm notes.txt")]
    [InlineData("gh pr close 1")]
    [InlineData("gh pr close 1 --comment done")]
    [InlineData("gh pr close 1; rm -d old")]
    [InlineData("gh repo unarchive o/r")]
    [InlineData("gh repo list --archived")]
    [InlineData("gh api x -X GET -f name=DELETE")]
    [InlineData("gh api x; echo -X DELETE")]
    [InlineData("gh api repos/o/r -f private=true")]
    [InlineData("gh api repos/o/r -f visibility=private")]
    [InlineData("gh api graphql -f query=query{viewer{login}}")]
    [InlineData("gh pr view 1 --json mergeable")]
    [InlineData("gh auth status")]
    [InlineData("ghx pr merge 1")]
    [InlineData("gh pr mergex")]
    [InlineData("gh help pr merge")]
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
