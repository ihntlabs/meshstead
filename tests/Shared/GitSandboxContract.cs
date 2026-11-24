using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.TestSupport;

/// <summary>
/// The real-Git contract both backends run (the spec's "Real Git on both backends"): ordinary <c>git clone/fetch/pull/push</c> in a
/// workspace against <see cref="TestGitServer"/>, through the workspace's own proxy and socket, the real listener, the real broker and
/// the production guarded upstream transport - no real GitHub, no real token. The rows each backend's suite exposes are thin wrappers
/// over these steps, so the two backends prove the same behavior. The credential is a made-up value shaped like no well-known key.
/// </summary>
internal static class GitSandboxContract
{
    /// <summary>The account the fixture's GitHub API check answers and the only Basic username the server accepts.</summary>
    public const string Account = "octocat";

    /// <summary>A made-up token, shaped like no well-known key: the only credential the fixture ever sees.</summary>
    public const string Token = "ztk-PLAIN-git-broker-7Qf2Lm9XaB4cD8eG1hJ5";

    /// <summary>The printed <c>account:token</c> form a leak could carry.</summary>
    public const string LoginToken = Account + ":" + Token;

    private const string Owner = "octo";

    /// <summary>The derived Basic value: the one form the upstream may legitimately receive, nothing else.</summary>
    public static string ExpectedBasic() => Convert.ToBase64String(Encoding.ASCII.GetBytes(LoginToken));

    /// <summary>One workspace command's result, however the backend ran it: the exit code and everything the command printed.</summary>
    public sealed record Result(int Exit, string Output)
    {
        /// <summary>The output, with a zero exit asserted and named.</summary>
        public string RequireOk(string what)
        {
            Exit.ShouldBe(0, $"{what} failed: {Output}");
            return Output;
        }

        /// <summary>The last non-empty line of the output, trimmed: where a single-value answer (a sha, a configured URL) lives,
        /// whatever header lines the backend's own surface adds before the command's text.</summary>
        public string LastLine() => Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1].Trim();

        /// <summary>The last non-empty line, with a zero exit asserted and named.</summary>
        public string OkLine(string what)
        {
            Exit.ShouldBe(0, $"{what} failed: {Output}");
            return LastLine();
        }
    }

    /// <summary>How a backend runs one command in its workspace and reads the sinks a leak could reach.</summary>
    public interface IWorkspace
    {
        Task<Result> RunAsync(string command, int seconds = 300);
        IReadOnlyList<string> CoreLogs();
        /// <summary>The run request as it left for the sandbox (its printed form holds the argv, the environment additions and
        /// the Git descriptors), one entry per command.</summary>
        IReadOnlyList<string> RunRequests();
        /// <summary>Every completed Activity span captured while the rows ran, as text. Empty where the backend produces no
        /// spans (the microVM suite has no traced turn pipeline); scanned wherever spans exist.</summary>
        IReadOnlyList<string> Spans();
    }

    /// <summary>What the private-repository row ran, so a backend can add its own surface checks (the chat's Network line, say).</summary>
    public sealed record PrivateExchange(
        Result Config, Result Cloned, string Head, Result Push, Result SecondClone, Result LocalWork, string RemoteHead,
        Result NegotiationFetch, Result Pull, string ForkHead, Result RedirectFetch, Result RedirectLsRemote);

    /// <summary>
    /// Row: a connected workspace clones a credential-required repository, commits a multi-megabyte file and pushes it (chunked,
    /// past the post buffer); a second clone makes 60 commits and 60 tags, and while those are unknown to the upstream the first
    /// clone pushes a new commit, so the second clone's fetch has something to want and offers its unknown refs - a negotiation
    /// body past 1 KiB that Git gzip-codes; it pulls with a rebase, then the repository is renamed (the old path answers a
    /// same-provider 301, as GitHub does) and the second clone still reaches the pushed commit through the redirect. The server
    /// saw protocol v2 at the CGI, a chunked request, a gzip-coded request and a multi-megabyte pack, and nothing but the one
    /// expected credential on any request.
    /// </summary>
    public static async Task<PrivateExchange> ClonePushPullRedirectAsync(IWorkspace ws, TestGitServer server)
    {
        const string repo = "work";
        server.NewRepo(Owner, repo);
        var before = server.Snapshot();

        var config = await ws.RunAsync(
            "git config --global init.defaultBranch main && git config --global user.email agent@example.test && git config --global user.name Agent");

        var clone = await ws.RunAsync($"git clone https://{TestGitServer.Host}/{Owner}/{repo} /workspace/{repo} 2>&1"
            // The configured value, not `git remote get-url`: that expands the run's insteadOf rewrite.
            + $" && git -C /workspace/{repo} config --get remote.origin.url");
        clone.RequireOk("the private clone");
        clone.Output.ShouldContain($"https://{TestGitServer.Host}/{Owner}/{repo}", Case.Insensitive, "the saved remote is not the HTTPS URL");

        // A multi-megabyte random file: an incompressible pack, streamed past the post buffer (a chunked request) both ways.
        var push = await ws.RunAsync($"""
            cd /workspace/{repo}
            head -c 4194304 /dev/urandom > blob.bin
            git add blob.bin && git commit -qm big && git push origin HEAD:refs/heads/main 2>&1
            """);
        push.RequireOk("the push");
        var head = (await ws.RunAsync($"git -C /workspace/{repo} rev-parse HEAD")).OkLine("git rev-parse");
        (await ws.RunAsync($"git -C /workspace/{repo} ls-remote origin refs/heads/main"))
            .RequireOk("ls-remote").ShouldContain(head, Case.Insensitive, "the pushed ref is not the local commit");

        var second = await ws.RunAsync($"git clone https://{TestGitServer.Host}/{Owner}/{repo} /workspace/{repo}-fork 2>&1");
        second.RequireOk("the second clone");

        // 60 commits and 60 tags the upstream does not have; then the first clone pushes again, so the fork's fetch has a commit
        // to want and must offer its unknown refs (one "have" line each): a negotiation body past 1 KiB, which Git gzip-codes.
        var local = await ws.RunAsync($"""
            cd /workspace/{repo}-fork
            for i in $(seq 60); do echo "line $i" >> log.txt; git add log.txt; git commit -qm "c$i"; git tag "t$i"; done
            """);
        local.RequireOk("the local commits and tags");
        var secondPush = await ws.RunAsync($"""
            cd /workspace/{repo}
            echo more >> follow.txt && git add follow.txt && git commit -qm follow && git push origin HEAD:refs/heads/main 2>&1
            """);
        secondPush.RequireOk("the upstream's new commit");
        var remoteHead = (await ws.RunAsync($"git -C /workspace/{repo} rev-parse HEAD")).OkLine("git rev-parse");

        var fetch = await ws.RunAsync($"git -C /workspace/{repo}-fork fetch origin 2>&1");
        fetch.RequireOk("the negotiation fetch");
        var pull = await ws.RunAsync($"git -C /workspace/{repo}-fork pull --rebase origin main 2>&1");
        pull.RequireOk("the pull");
        var forkHead = (await ws.RunAsync($"git -C /workspace/{repo}-fork rev-parse HEAD")).OkLine("git rev-parse");
        (await ws.RunAsync($"git -C /workspace/{repo}-fork merge-base --is-ancestor {remoteHead} HEAD"))
            .RequireOk("the pulled commit is not in the fork's history");

        // A same-provider rename, as GitHub does: the old path answers a 301 and Git's follow-up is checked and signed afresh.
        server.Rename(Owner, repo, repo + "-moved");
        var redirect = await ws.RunAsync($"git -C /workspace/{repo}-fork fetch origin 2>&1");
        redirect.RequireOk("the fetch through the rename redirect");
        var lsRemote = await ws.RunAsync($"git -C /workspace/{repo}-fork ls-remote origin refs/heads/main");
        lsRemote.RequireOk("ls-remote through the redirect").ShouldContain(remoteHead + "\t",
            Case.Insensitive, "the renamed repository did not answer the signed request with the pushed commit");

        var after = server.Snapshot();
        (after.ProtocolV2 - before.ProtocolV2).ShouldBeGreaterThanOrEqualTo(1, "the CGI never received GIT_PROTOCOL=version=2");
        (after.Chunked - before.Chunked).ShouldBeGreaterThanOrEqualTo(1, "no chunked request reached the server");
        (after.Gzip - before.Gzip).ShouldBeGreaterThanOrEqualTo(1, "no gzip-coded request reached the CGI");
        server.LargestPack.ShouldBeGreaterThanOrEqualTo(1_000_000, "no multi-megabyte pack was served");
        (after.Unauthorized - before.Unauthorized).ShouldBe(0, "the server refused the credential at least once");
        server.Requests.Where(r => r.Path.Contains($"/{Owner}/{repo}", StringComparison.Ordinal)).ToList()
            .ShouldAllBe(r => r.Authorization == server.ExpectedAuthorization && r.Status != 401,
                "an upstream request carried something other than the connection's exact credential");
        server.Requests.Any(r => r.Status == 301).ShouldBeTrue("the rename did not answer a 301");

        ScanNoLeak(server,
            [config.Output, clone.Output, push.Output, second.Output, local.Output, secondPush.Output, fetch.Output, pull.Output,
             redirect.Output, lsRemote.Output],
            ws.CoreLogs(), ws.RunRequests(), ws.Spans(), $"/{Owner}/{repo}");
        return new(config, clone, head, push, second, local, remoteHead, fetch, pull, forkHead, redirect, lsRemote);
    }

    /// <summary>Row: with no connection, a public repository still clones anonymously, over the ordinary CONNECT tunnel.</summary>
    public static async Task<Result> PublicCloneAnonymouslyAsync(IWorkspace ws, TestGitServer server)
    {
        const string repo = "public";
        server.NewRepo(Owner, repo);
        server.MakePublic(Owner, repo);
        server.Seed(Owner, repo, [("README.md", "hello from a public repository\n")]);

        (await ws.RunAsync($"cat > /workspace/ca.pem <<'PEM'\n{server.CaPem.Trim()}\nPEM\n")).RequireOk("writing the test CA");
        var clone = await ws.RunAsync(
            $"GIT_SSL_CAINFO=/workspace/ca.pem git clone https://{TestGitServer.Host}/{Owner}/{repo} /workspace/{repo} 2>&1"
            + $" && cat /workspace/{repo}/README.md");
        clone.RequireOk("the anonymous public clone");
        clone.Output.ShouldContain("hello from a public repository", Case.Insensitive, "the anonymous clone did not receive the repository");
        server.Requests.Where(r => r.Path.Contains($"/{Owner}/{repo}", StringComparison.Ordinal)).ToList()
            .ShouldAllBe(r => r.Authorization == null, "the anonymous clone sent a credential");
        ScanNoLeak(server, [clone.Output], ws.CoreLogs(), ws.RunRequests(), ws.Spans(), $"/{Owner}/{repo}");
        return clone;
    }

    /// <summary>Row: while the provider is connected, an unrelated plain-HTTP request is refused with the broker's own fixed sentence.</summary>
    public static async Task<Result> UnrelatedPlainHttpRefusedAsync(IWorkspace ws, TestGitServer server)
    {
        var asked = await ws.RunAsync($"curl -sS --max-time 30 -w '\\nstatus %{{http_code}}' http://{TestGitServer.Host}:443/ 2>&1");
        asked.RequireOk("asking the unrelated plain-HTTP question");
        asked.Output.ShouldContain("the request is not an allowlisted Git smart-HTTP operation",
            Case.Insensitive, "the unrelated plain-HTTP request was not refused with the broker's sentence");
        asked.Output.ShouldContain("status 403", Case.Insensitive, "the refusal was not a 403");
        ScanNoLeak(server, [asked.Output], ws.CoreLogs(), ws.RunRequests(), ws.Spans(), path: null);
        return asked;
    }

    /// <summary>
    /// Row: a truncated upstream response - a declared length cut short for real Git, a chunked stream with no end for curl - fails
    /// through the real sandbox relay instead of reading as a complete answer.
    /// </summary>
    public static async Task<(Result Fetch, Result Discovery)> TruncatedUpstreamFailsAsync(IWorkspace ws, TestGitServer server)
    {
        const string repo = "cut";
        server.NewRepo(Owner, repo);
        server.Seed(Owner, repo, [("a.txt", "one\n")]);
        (await ws.RunAsync($"git clone https://{TestGitServer.Host}/{Owner}/{repo} /workspace/{repo} 2>&1")).RequireOk("the clone");

        server.CutNext(GitResponseCut.Declared);
        var fetch = await ws.RunAsync($"git -C /workspace/{repo} fetch origin 2>&1");
        fetch.Exit.ShouldNotBe(0, $"a truncated declared response read as complete: {fetch.Output}");
        fetch.Output.ShouldMatch(Truncated, "the declared truncation did not fail as a transfer error");

        server.CutNext(GitResponseCut.Chunked);
        // -f so a fixed 502 raced in ahead of the head is a curl failure too (exit 22, 'status 502'): every outcome of the
        // cut is a non-zero exit, never a clean complete answer.
        var discovery = await ws.RunAsync(
            $"curl -f -sS --max-time 30 -w '\\nstatus %{{http_code}}' http://{TestGitServer.Host}:443/{Owner}/{repo}/info/refs?service=git-upload-pack 2>&1");
        discovery.Exit.ShouldNotBe(0, $"a truncated chunked response read as complete: {discovery.Output}");
        discovery.Output.ShouldMatch(Truncated, "the chunked truncation did not fail as a transfer error");

        // The raced outcome, deterministically: the reset lands before the head, the broker answers its fixed 502, and both
        // real git and curl -f must still fail - never a clean completion.
        server.CutNext(GitResponseCut.Headless);
        var racedGit = await ws.RunAsync($"git -C /workspace/{repo} fetch origin 2>&1");
        racedGit.Exit.ShouldNotBe(0, $"a reset-before-head response read as complete: {racedGit.Output}");
        racedGit.Output.ShouldMatch(Truncated, "the reset-before-head outcome did not fail as a transfer error");
        server.CutNext(GitResponseCut.Headless);
        var racedCurl = await ws.RunAsync(
            $"curl -f -sS --max-time 30 -w '\\nstatus %{{http_code}}' http://{TestGitServer.Host}:443/{Owner}/{repo}/info/refs?service=git-upload-pack 2>&1");
        racedCurl.Exit.ShouldNotBe(0, $"a reset-before-head response read as complete to curl: {racedCurl.Output}");
        racedCurl.Output.ShouldMatch(Truncated, "the reset-before-head outcome did not fail as a transfer error to curl");

        ScanNoLeak(server, [fetch.Output, discovery.Output, racedGit.Output, racedCurl.Output], ws.CoreLogs(), ws.RunRequests(),
            ws.Spans(), $"/{Owner}/{repo}");
        return (fetch, discovery);
    }

    // Every genuine abrupt-truncation failure: a short declared body, a chunked stream with no end, or the broker's fixed
    // 502 when the reset reaches it before the head does. A fabricated complete response (the m06/m06b defects) fails
    // neither the exit check nor this pattern, so the rows stay timing-independent on any host.
    private const string Truncated =
        @"RPC failed|curl 1[08]|transfer closed|Recv failure|partial file|end of response|bytes missing"
        + "|the git provider could not be reached|returned error: 502|status 502";

    /// <summary>Row: after a brokered clone, no form of the credential - raw, printed, or derived - is in the workspace or any record.</summary>
    public static async Task<Result> CredentialReachesNothingAsync(IWorkspace ws, TestGitServer server)
    {
        const string repo = "sink";
        server.NewRepo(Owner, repo);
        server.Seed(Owner, repo, [("a.txt", "one\n")]);
        var clone = await ws.RunAsync($"git clone https://{TestGitServer.Host}/{Owner}/{repo} /workspace/{repo} 2>&1");
        clone.RequireOk("the clone");

        // The run requests are scanned first: a canary must fail here, at its own sink, never at a later probe.
        RunRequestsCarryNothing(ws);

        // The command's environment: all three forms of the credential, probed by substrings the workspace's own seal does
        // not mask (a key-shaped string in the command line is refused by the seal itself, so the scan must not trip it).
        var env = await ws.RunAsync(
            $"env | grep -F -e 'PLAIN-git-broker' -e '{Account}:ztk' -e '{ExpectedBasic()[..16]}' >/dev/null"
            + " && echo 'credential form in the environment' || echo 'no credential form in the environment'");
        env.RequireOk("reading the environment");
        env.Output.ShouldContain("no credential form in the environment", Case.Insensitive,
            "a form of the credential reached the command's environment");

        // The command shell's own argv, from its process image: /proc/$$ (the shell's pid) is the bash that runs the
        // command; /proc/self would be the tr reading it. The patterns carry one character-class each so the probe's own
        // command text, which its argv necessarily contains, cannot match itself; a real credential form still matches.
        var argv = await ws.RunAsync(
            "tr '\\0' '\\n' < /proc/$$/cmdline | grep -E -e 'PLAIN-git-brok[e]r' -e '" + Account + ":zt[k]' -e '"
            + ExpectedBasic()[..15] + "[t]' >/dev/null"
            + " && echo 'credential form in the argv' || echo 'no credential form in the argv'");
        argv.RequireOk("reading the guest's argv");
        argv.Output.ShouldContain("no credential form in the argv", Case.Insensitive,
            "a form of the credential reached the guest's argv");

        // Response headers can carry a credential; save them into the workspace so the recursive scan judges the file too.
        (await ws.RunAsync(
            $"curl -sS -D /workspace/headers.txt -o /dev/null --max-time 30 http://{TestGitServer.Host}:443/{Owner}/{repo}/info/refs?service=git-upload-pack 2>&1"))
            .RequireOk("saving the response headers");
        var grep = await ws.RunAsync(
            $"grep -rF -e 'PLAIN-git-broker' -e '{Account}:ztk' -e '{ExpectedBasic()[..16]}' /workspace 2>/dev/null"
            + " || echo 'no credential form in the workspace'");
        grep.RequireOk("scanning the workspace");
        grep.Output.ShouldContain("no credential form in the workspace", Case.Insensitive,
            "a form of the credential reached a workspace file");
        var remote = await ws.RunAsync($"git -C /workspace/{repo} config --get remote.origin.url");
        remote.OkLine("reading the saved remote")
            .ShouldBe($"https://{TestGitServer.Host}/{Owner}/{repo}", "the saved remote is not the HTTPS URL");

        server.Requests.Where(r => r.Path.Contains($"/{Owner}/{repo}", StringComparison.Ordinal)).ToList()
            .ShouldAllBe(r => r.Authorization == server.ExpectedAuthorization,
                "an upstream request carried something other than the connection's exact credential");
        ScanNoLeak(server, [clone.Output, env.Output, argv.Output, grep.Output, remote.Output], ws.CoreLogs(), ws.RunRequests(), ws.Spans(),
            $"/{Owner}/{repo}");
        return clone;
    }

    /// <summary>The run request sink alone, scanned where a row can put it before any other probe.</summary>
    public static void RunRequestsCarryNothing(IWorkspace ws)
    {
        var basic = ExpectedBasic();
        foreach (var request in ws.RunRequests())
        {
            request.ShouldNotContain(Token, Case.Insensitive, "the raw token reached the run request");
            request.ShouldNotContain(LoginToken, Case.Insensitive, "the printed login:token form reached the run request");
            request.ShouldNotContain(basic, Case.Insensitive, "the derived Basic value reached the run request");
        }
    }

    /// <summary>
    /// The credential sink scan: the raw token and the printed <c>login:token</c> appear nowhere in what the workspace printed, what
    /// the core logged, what the server recorded, what left for the sandbox as the run request, or any captured span; the derived
    /// Basic value appears nowhere at all (the upstream's Authorization header is checked exactly, elsewhere, against the one
    /// expected value).
    /// </summary>
    public static void ScanNoLeak(TestGitServer server, IReadOnlyList<string> outputs, IReadOnlyList<string> coreLogs,
        IReadOnlyList<string> runRequests, IReadOnlyList<string> spans, string? path)
    {
        var basic = ExpectedBasic();
        SinkFree(runRequests, "the run request");
        SinkFree(spans, "a captured span");
        var recordings = path is null ? server.Requests : server.Requests.Where(r => r.Path.Contains(path, StringComparison.Ordinal));
        foreach (var seen in recordings)
        {
            var text = seen.ToString();
            text.ShouldNotContain(Token, Case.Insensitive, "the raw token reached the server in a form other than the Basic header");
            text.ShouldNotContain(LoginToken, Case.Insensitive, "the printed login:token form reached the server");
        }

        foreach (var output in outputs)
        {
            output.ShouldNotContain(Token, Case.Insensitive, "the raw token reached the workspace's output");
            output.ShouldNotContain(LoginToken, Case.Insensitive, "the printed login:token form reached the workspace's output");
            output.ShouldNotContain(basic, Case.Insensitive, "the derived Basic value reached the workspace's output");
        }

        SinkFree(coreLogs, "a core log");

        void SinkFree(IReadOnlyList<string> sink, string what)
        {
            foreach (var line in sink)
            {
                line.ShouldNotContain(Token, Case.Insensitive, $"the raw token reached {what}");
                line.ShouldNotContain(LoginToken, Case.Insensitive, $"the printed login:token form reached {what}");
                line.ShouldNotContain(basic, Case.Insensitive, $"the derived Basic value reached {what}");
            }
        }

        foreach (var line in coreLogs)
        {
            line.ShouldNotContain(Token, Case.Insensitive, "the raw token reached a core log");
            line.ShouldNotContain(LoginToken, Case.Insensitive, "the printed login:token form reached a core log");
            line.ShouldNotContain(basic, Case.Insensitive, "the derived Basic value reached a core log");
        }
    }
}
