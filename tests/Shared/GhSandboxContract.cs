using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.TestSupport;

/// <summary>
/// The real-<c>gh</c> contract both backends run: the image's own <c>gh</c> 2.105.0 through the workspace's network socket, the real
/// listener, gate and broker, and the production transports, against <see cref="TestGitHubApi"/>. No real GitHub, no real token. Each
/// backend's suite wraps these rows, so both prove the same behaviour; every row also runs <see cref="GitSandboxContract"/>'s sink scan and
/// checks every credential the fixture saw.
/// </summary>
internal static class GhSandboxContract
{
    public const string NotAvailable =
        "GitHub isn't available to this command. The person you're answering may not have connected it (Settings > Connections), or this message can't use it. Don't ask for a token here.";

    public const string Ambiguous = "another command makes the git credential ambiguous; try again when it ends";
    public const string Unavailable = "git credentials are unavailable; reconnect in Settings > Connections";
    public const string Placeholder = "meshstead-placeholder";

    /// <summary>Row 1: gh asks who it is, opens a pull request, reads it and asks GraphQL; every request carried the one Bearer value.</summary>
    public static async Task PullRequestsAsync(GitSandboxContract.IWorkspace ws, TestGitServer server)
    {
        var from = server.Api.Requests.Count;
        var user = await ws.RunAsync("gh api user --jq .login 2>&1");
        user.OkLine("gh api user").ShouldBe("octocat");
        var create = await ws.RunAsync("gh pr create -R octo/work --head feature --base main --title 'a change' --body b 2>&1");
        create.OkLine("gh pr create").ShouldBe("https://github.com/octo/work/pull/1");
        var view = await ws.RunAsync("gh pr view 1 -R octo/work 2>&1");
        view.RequireOk("gh pr view").ShouldContain("a change");
        var graphQl = await ws.RunAsync("gh api graphql -f query='query Viewer{viewer{login}}' --jq .data.viewer.login 2>&1");
        graphQl.OkLine("gh api graphql").ShouldBe("octocat");

        var seen = server.Api.Requests.Skip(from).ToList();
        seen.ShouldNotBeEmpty();
        seen.ShouldAllBe(r => r.Host == TestGitServer.ApiHost && r.Authorization == server.Api.ExpectedAuthorization);
        seen.Select(r => r.Operation).ShouldContain("PullRequestCreate");
        Scan(ws, server, [user, create, view, graphQl]);
    }

    /// <summary>Row 2: a log's download, which the provider redirects to a host that is not signed, arrives whole; that host saw no credential and three headers of the workspace's at most.</summary>
    public static async Task LogDownloadAsync(GitSandboxContract.IWorkspace ws, TestGitServer server)
    {
        var from = server.Api.Requests.Count;
        var log = await ws.RunAsync(
            "gh api repos/octo/work/actions/jobs/1/logs > /workspace/log.bin; echo \"gh $?\"; stat -c 'bytes %s' /workspace/log.bin; sha256sum < /workspace/log.bin 2>&1; rm -f /workspace/log.bin");
        log.RequireOk("the log download").ShouldContain("gh 0\n");
        log.Output.ShouldContain($"bytes {TestGitHubApi.LogBytes}\n");
        log.Output.ShouldContain(server.Api.LogHash);

        var hop = server.Api.Requests.Skip(from).Single(r => r.Host == TestGitServer.LogsHost);
        hop.Authorization.ShouldBeNull("the host the download was redirected to saw a credential");
        hop.Target.ShouldBe("/x?sig=1");
        hop.HeaderNames.ShouldBeSubsetOf(["Accept", "Accept-Encoding", "Range", "Host"]);
        Scan(ws, server, [log]);
    }

    /// <summary>Row 3: a release upload of 64 MiB arrives whole, signed, at the uploads host.</summary>
    public static async Task ReleaseUploadAsync(GitSandboxContract.IWorkspace ws, TestGitServer server)
    {
        var from = server.Api.Requests.Count;
        var upload = await ws.RunAsync($"""
            head -c {TestGitHubApi.LogBytes} /dev/urandom > /workspace/up.bin
            gh release upload v1 /workspace/up.bin -R octo/work 2>&1
            echo "gh $?"
            sha256sum < /workspace/up.bin
            rm -f /workspace/up.bin
            """);
        upload.RequireOk("the upload").ShouldContain("gh 0\n");
        var sent = server.Api.LastUpload.ShouldNotBeNull();
        sent.Bytes.ShouldBe(TestGitHubApi.LogBytes);
        upload.Output.ShouldContain(sent.Hash);
        server.Api.Requests.Skip(from).Where(r => r.Host == TestGitServer.UploadsHost).ShouldHaveSingleItem()
            .Authorization.ShouldBe(server.Api.ExpectedAuthorization);
        Scan(ws, server, [upload]);
    }

    /// <summary>Row 4: a script's plain-HTTP request through the proxy is signed, and its own credential never forwarded; the same URL over TLS is the workspace's own and is not.</summary>
    public static async Task ProxyIsSignedAndTlsIsNotAsync(GitSandboxContract.IWorkspace ws, TestGitServer server)
    {
        var from = server.Api.Requests.Count;
        var proxied = await ws.RunAsync("curl -sS --max-time 30 -H 'Authorization: token of-its-own' -w '\\nstatus %{http_code}' http://api.github.com:443/user 2>&1");
        proxied.RequireOk("curl through the proxy").ShouldContain("status 200");
        server.Api.Requests.Skip(from).ShouldHaveSingleItem().Authorization.ShouldBe(server.Api.ExpectedAuthorization);

        (await ws.RunAsync($"cat > /workspace/ca.pem <<'PEM'\n{server.CaPem.Trim()}\nPEM\n")).RequireOk("writing the test CA");
        var direct = await ws.RunAsync("curl -sS --max-time 30 --cacert /workspace/ca.pem -w '\\nstatus %{http_code}' https://api.github.com/user 2>&1");
        direct.RequireOk("curl over TLS").ShouldContain("status 401");
        server.Api.Requests.Skip(from + 1).ShouldHaveSingleItem().Authorization.ShouldBeNull("a request over the workspace's own TLS was signed");
        server.Api.Requests.Skip(from).ShouldAllBe(r => r.Authorization == null || r.Authorization == server.Api.ExpectedAuthorization);
        Scan(ws, server, [proxied, direct]);
    }

    /// <summary>
    /// Row 5: after signed requests, no byte form of the token is in the command's environment, gh's settings or any small file of the guest;
    /// and the placeholder is one constant in two people's workspaces. The scan is shown to find what is there: a planted file.
    /// </summary>
    public static async Task TokenNowhereInTheGuestAsync(IReadOnlyList<GitSandboxContract.IWorkspace> two, TestGitServer server)
    {
        two.Count.ShouldBe(2);
        var placeholders = new List<string>();
        foreach (var (ws, login) in new[] { (two[0], "octocat"), (two[1], "hubot") })
        {
            (await ws.RunAsync("gh api user --jq .login 2>&1")).OkLine("gh api user").ShouldBe(login);
            // Each pattern holds a character class, so the command that carries them cannot match itself.
            string[] forms =
            [
                Pattern(GitSandboxContract.Token[4..]), Pattern(GitSandboxContract.Account + ":ztk"), Pattern(GitSandboxContract.ExpectedBasic()[..20]),
                Pattern(Convert.ToBase64String(Encoding.ASCII.GetBytes(GitSandboxContract.Token))[..20]), Pattern(TestGitHubApi.SecondToken[4..]),
                Pattern(Convert.ToBase64String(Encoding.ASCII.GetBytes(TestGitHubApi.SecondToken))[..20]),
            ];
            var patterns = string.Join(" ", forms.Select(p => $"-e '{p}'"));
            var env = await ws.RunAsync($"env | grep -cE {patterns}; env | grep -c MESHSTEAD_SIGNED_HOSTS");
            env.Output.ShouldEndWith("0\n1".ReplaceLineEndings("\n") + (env.Output.EndsWith('\n') ? "\n" : ""), Case.Sensitive, "a form of the token is in the command's environment");
            var config = await ws.RunAsync("cat ~/.cache/meshstead-gh/config.yml");
            config.RequireOk("reading gh's settings").ShouldContain("http_unix_socket: /run/meshstead/egress.sock");
            // Every file of at most 1 MiB, on every file system a command may write: the root, the workspace and the in-memory ones.
            var files = await ws.RunAsync($"""
                printf 'planted-mark%s' er-1 > /workspace/planted
                find / /workspace /tmp /dev/shm /run -xdev -type f -size -1025k -exec grep -lE -e 'planted-mark[e]r-1' {patterns} {"{}"} + 2>/dev/null | sort -u
                rm -f /workspace/planted
                """);
            files.Output.TrimEnd('\n').Split('\n').Where(l => l.StartsWith('/')).ShouldBe(["/workspace/planted"], "a file of the guest holds a form of the token");
            placeholders.Add((await ws.RunAsync("gh auth token")).OkLine("gh auth token"));
            Scan(ws, server, [env, config, files]);
        }
        placeholders.ShouldBe([Placeholder, Placeholder]);
    }

    /// <summary>Row 6: with no connection, gh says where the person connects one and asks nothing; a private clone fails as Git says; a public one works. The caller checks the core's own sentence on <c>Private</c>.</summary>
    public static async Task<GitSandboxContract.Result> NotConnectedAsync(GitSandboxContract.IWorkspace ws, TestGitServer server)
    {
        var from = server.Api.Requests.Count;
        var list = await ws.RunAsync("gh pr list -R octo/work 2>&1; echo \"gh $?\"");
        list.RequireOk("running gh").ShouldContain(NotAvailable + "\ngh 4");
        server.Api.Requests.Count.ShouldBe(from, "gh asked something with no connection");

        (await ws.RunAsync($"cat > /workspace/ca.pem <<'PEM'\n{server.CaPem.Trim()}\nPEM\n")).RequireOk("writing the test CA");
        server.NewRepo("octo", "hidden");
        var hidden = await ws.RunAsync("GIT_TERMINAL_PROMPT=0 GIT_SSL_CAINFO=/workspace/ca.pem git clone https://github.com/octo/hidden /workspace/hidden 2>&1");
        hidden.Exit.ShouldNotBe(0);
        hidden.Output.ShouldContain("could not read Username for 'https://github.com'");
        server.NewRepo("octo", "open");
        server.MakePublic("octo", "open");
        server.Seed("octo", "open", [("README.md", "hello from an open repository\n")]);
        var open = await ws.RunAsync("GIT_SSL_CAINFO=/workspace/ca.pem git clone -q https://github.com/octo/open /workspace/open 2>&1 && cat /workspace/open/README.md");
        open.RequireOk("the public clone").ShouldContain("hello from an open repository");
        Scan(ws, server, [list, hidden, open]);
        return hidden;
    }

    /// <summary>Row 7: a connection whose secret cannot be used fails closed, says where to reconnect, and sends nothing.</summary>
    public static async Task UnavailableAsync(GitSandboxContract.IWorkspace ws, TestGitServer server)
    {
        var from = server.Api.Requests.Count;
        var user = await ws.RunAsync("gh api user 2>&1; echo \"gh $?\"");
        user.RequireOk("running gh").ShouldContain(Unavailable);
        user.Output.ShouldNotContain("gh 0");
        server.Api.Requests.Count.ShouldBe(from, "a request was sent with no usable connection");
        Scan(ws, server, [user]);
    }

    /// <summary>
    /// Row 8: two people's commands open together in one workspace are both refused as ambiguous, and nothing is sent with either's
    /// credential; each alone commits under its own person's identity.
    /// </summary>
    public static async Task TwoPeopleAtOnceAsync(GitSandboxContract.IWorkspace a, GitSandboxContract.IWorkspace b, string emailOfA, string emailOfB, TestGitServer server)
    {
        var from = server.Api.Requests.Count;
        // Each waits for the other to have started before it asks, and for the other to have asked before it ends: both windows are open
        // throughout, whatever the machine's speed. A minute's bound, so a row that cannot meet ends as a failure.
        static string Together(string me, string other) => $"""
            wait_for() {"{"} for i in $(seq 600); do [ -e "$1" ] && return 0; sleep 0.1; done; return 1; {"}"}
            touch /workspace/started-{me}
            wait_for /workspace/started-{other} || echo never-met
            gh api user 2>&1; echo "gh $?"
            touch /workspace/asked-{me}
            wait_for /workspace/asked-{other} || echo never-asked
            """;
        var both = await Task.WhenAll(a.RunAsync(Together("a", "b")), b.RunAsync(Together("b", "a")));
        foreach (var one in both)
        {
            one.RequireOk("running gh beside another's command").ShouldNotContain("never-");
            one.Output.ShouldContain(Ambiguous);
            one.Output.ShouldNotContain("gh 0");
        }
        server.Api.Requests.Count.ShouldBe(from, "a request was signed while two people's commands were open");

        foreach (var (ws, login, email) in new[] { (a, "octocat", emailOfA), (b, "hubot", emailOfB) })
        {
            // Each account's token is its own, so the API's answer says whose credential signed the request.
            (await ws.RunAsync("gh api user --jq .login 2>&1")).OkLine("gh alone").ShouldBe(login);
            var commit = await ws.RunAsync("rm -rf /workspace/mine && git init -q /workspace/mine && cd /workspace/mine && git commit -q --allow-empty -m x && git log -1 --format=%ae");
            commit.OkLine("the commit").ShouldBe(email);
            Scan(ws, server, [commit]);
        }
        emailOfA.ShouldNotBe(emailOfB);
        Scan(a, server, both);
    }

    /// <summary>Row 9: the connection removed while a download streams ends it incomplete.</summary>
    public static async Task RemovedMidDownloadAsync(GitSandboxContract.IWorkspace ws, TestGitServer server, Func<Task> remove)
    {
        var reached = server.Api.HoldLog();
        try
        {
            var downloading = ws.RunAsync(
                "gh api repos/octo/work/actions/jobs/1/logs > /workspace/cut.bin; echo \"gh $?\"; stat -c 'bytes %s' /workspace/cut.bin; rm -f /workspace/cut.bin");
            (await Task.WhenAny(reached, downloading)).ShouldBe(reached, "the download ended before its first part was sent");

            await remove();

            var cut = await downloading.WaitAsync(TimeSpan.FromSeconds(60));
            cut.RequireOk("running the download").ShouldNotContain("gh 0\n");
            var bytes = long.Parse(Regex.Match(cut.Output, @"bytes (\d+)").Groups[1].Value);
            bytes.ShouldBeLessThan(TestGitHubApi.LogBytes, "a download whose connection was removed read as complete");
            Scan(ws, server, [cut]);
        }
        finally
        {
            server.Api.ReleaseLog();
        }
    }

    /// <summary>Row 10: a commit's author is the connection's identity; git's own option still wins; a connection with none leaves Git's setting.</summary>
    public static async Task CommitIdentityAsync(GitSandboxContract.IWorkspace identified, GitSandboxContract.IWorkspace plain, string name, string email)
    {
        const string Commit = "rm -rf /workspace/id && git init -q /workspace/id && cd /workspace/id && ";
        foreach (var ws in new[] { identified, plain })
            (await ws.RunAsync("git config --global user.name Agent && git config --global user.email agent@example.test")).RequireOk("the global setting");

        (await identified.RunAsync(Commit + "git commit -q --allow-empty -m x && git log -1 --format='%an <%ae>'")).OkLine("a commit").ShouldBe($"{name} <{email}>");
        (await identified.RunAsync(Commit + "git config user.email repo@example.test && git commit -q --allow-empty -m x && git log -1 --format=%ae"))
            .OkLine("a commit in a repository with a setting").ShouldBe(email);
        (await identified.RunAsync(Commit + "git -c user.email=own@example.test commit -q --allow-empty -m x && git log -1 --format=%ae"))
            .OkLine("a commit with git -c").ShouldBe("own@example.test");
        (await identified.RunAsync(Commit + "GIT_AUTHOR_EMAIL=author@example.test git commit -q --allow-empty -m x && git log -1 --format=%ae"))
            .OkLine("a commit with GIT_AUTHOR_EMAIL").ShouldBe("author@example.test");
        (await plain.RunAsync(Commit + "git commit -q --allow-empty -m x && git log -1 --format='%an <%ae>'"))
            .OkLine("a commit with no identity").ShouldBe("Agent <agent@example.test>");
    }

    /// <summary><paramref name="text"/> as a pattern that matches it and not itself: its last character in a class of its own.</summary>
    private static string Pattern(string text) => Regex.Replace(text[..^1], @"[.+*?()\[\]{}|^$\\]", @"\$0") + "[" + text[^1] + "]";

    /// <summary>The existing sinks, and the API's own: no request carried a credential but the one Bearer value, and only to the API hosts.</summary>
    private static void Scan(GitSandboxContract.IWorkspace ws, TestGitServer server, IReadOnlyList<GitSandboxContract.Result> results)
    {
        GitSandboxContract.ScanNoLeak(server, [.. results.Select(r => r.Output)], ws.CoreLogs(), ws.RunRequests(), ws.Spans(), path: null);
        foreach (var request in server.Api.Requests)
        {
            if (request.Host == TestGitServer.LogsHost) request.Authorization.ShouldBeNull("a host that is not signed saw a credential");
            request.Target.ShouldNotContain(GitSandboxContract.Token);
            request.Target.ShouldNotContain(TestGitHubApi.SecondToken);
        }
        foreach (var sink in results.Select(r => r.Output).Concat(ws.CoreLogs()).Concat(ws.RunRequests()).Concat(ws.Spans()))
            sink.ShouldNotContain(TestGitHubApi.SecondToken, Case.Insensitive, "the second account's token reached a sink");
    }
}
