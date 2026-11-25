using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The bounded Git-use audit (credential-brokered Git, Task 8): a brokered request is recorded as one attempt - never a Git
/// outcome - only after the gate opened the connection and signed it, immediately before the one upstream send, and every open
/// window of the connection takes the entry, as it takes the bytes. Entries aggregate by connection, repository and operation,
/// the repository already normalized by the smart-HTTP classifier (one spelling, one optional <c>.git</c>); the 33rd unique entry
/// of a command is counted, never kept. A request the gate could not sign (a revocation at the pre-sign seam, a disallowed head)
/// records nothing. Repository and account never reach the console log or the model's Network line, and the credential never
/// reaches any printed or serialized form of the record.
/// </summary>
public sealed class GitUseTests
{
    private const string Host = "git.audit.test";
    private const string Account = "octocat";
    private const string Secret = "audit-secret-0123456789abcd";

    private static readonly GitKind Kind = new();

    private static string Basic(string secret) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Account}:{secret}"));

    private static EgressWindows Gate(Microsoft.Extensions.Logging.ILogger<EgressWindows>? log = null) =>
        new(new Egress.Policies { Policy = new(OrgOn: true) }, null, log, null, new GitProviderCatalog([Kind]));

    private static Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> ResolvedGit(Guid id, string secret) =>
        _ => Task.FromResult<IReadOnlyList<GitTransportOption>>(
            [new(new(Kind.Id, Host), Kind, id, new GitConnectionLease(Kind, id, Account, secret))]);

    // ---------------------------------------------------------------- Workspace heads

    private static byte[] DiscoveryHead(string target = "/Octo/Repo.git/info/refs?service=git-upload-pack") =>
        Encoding.ASCII.GetBytes(
            $"GET http://{Host}:443{target} HTTP/1.1\r\n" +
            $"Host: {Host}\r\n" +
            "User-Agent: git/2.43.0\r\n" +
            "Accept: */*\r\n" +
            "\r\n");

    private static byte[] UploadPackHead(long length) =>
        Encoding.ASCII.GetBytes(
            $"POST http://{Host}:443/octo/repo/git-upload-pack HTTP/1.1\r\n" +
            $"Host: {Host}\r\n" +
            "User-Agent: git/2.43.0\r\n" +
            "Accept: */*\r\n" +
            "Content-Type: application/x-git-upload-pack-request\r\n" +
            $"Content-Length: {length}\r\n" +
            "\r\n");

    private static byte[] ReceivePackHead(long length) =>
        Encoding.ASCII.GetBytes(
            $"POST http://{Host}:443/octo/repo/git-receive-pack HTTP/1.1\r\n" +
            $"Host: {Host}\r\n" +
            "User-Agent: git/2.43.0\r\n" +
            "Content-Type: application/x-git-receive-pack-request\r\n" +
            $"Content-Length: {length}\r\n" +
            "\r\n");

    private static byte[] NotAllowlistedHead() =>
        Encoding.ASCII.GetBytes(
            $"GET http://{Host}:443/not/git HTTP/1.1\r\n" +
            $"Host: {Host}\r\n" +
            "\r\n");

    private static HttpResponseMessage TextResponse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.ASCII) };

    private static async Task<byte[]> ReadToEndAsync(System.Net.Sockets.NetworkStream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // hang guard: the row's own gates decide
        var into = new MemoryStream();
        try
        {
            await stream.CopyToAsync(into, timeout.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (System.IO.IOException)
        {
            // A cut exchange closes how it closes; the bytes before the close are the evidence.
        }
        return into.ToArray();
    }

    /// <summary>
    /// One brokered exchange against a window already open on <paramref name="gate"/>: a connection admitted and served by the
    /// real broker over a loopback workspace stream, with nothing real upstream. The connection is ended, not disposed: the
    /// caller inspects the window and disposes the connection.
    /// </summary>
    private static async Task<EgressConnection> BrokeredAsync(EgressWindows gate, byte[] head, Egress.StubGitUpstream upstream, string body = "")
    {
        var connection = gate.Register(Egress.EgressHarness.Person);
        connection.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = new GitHttpBroker(upstream, TimeProvider.System).ServeAsync(pair.Served, connection, TimeSpan.FromMinutes(1),
            CancellationToken.None);
        await pair.Peer.WriteAsync(head);
        if (body.Length > 0) await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes(body));
        pair.PeerDone();
        await ReadToEndAsync(pair.Peer);
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        return connection;
    }

    // ---------------------------------------------------------------- Rows

    /// <summary>
    /// The recording seam: the broker records one attempt after Open and the atomic Sign, for every open window of the
    /// connection, as with bytes. The entry names kind, connection, account, repository and operation - the audit identity, never
    /// the credential.
    /// </summary>
    [Fact]
    public async Task a_signed_request_is_recorded_as_one_attempt_on_every_open_window()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var a = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        using var b = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        var upstream = new Egress.StubGitUpstream();
        upstream.Answer(TextResponse("001e# service=git-upload-pack\n"));

        using var connection = await BrokeredAsync(gate, DiscoveryHead(), upstream);

        var expected = new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.Fetch, 1);
        a.Record.GitUses.ShouldBe([expected]);
        b.Record.GitUses.ShouldBe([expected]);
        // The attempt says nothing about Git's own answer: the upstream saw exactly one signed request, that is all the row claims.
        upstream.Requests.ShouldHaveSingleItem().Authorization.ShouldBe($"Basic {Basic(Secret)}");
    }

    /// <summary>
    /// The printed and serialized forms of the record hold the audit identity but never the secret or the derived Basic value.
    /// </summary>
    [Fact]
    public async Task the_records_own_forms_hold_no_piece_of_the_credential()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        var upstream = new Egress.StubGitUpstream();
        upstream.Answer(TextResponse("001e# service=git-upload-pack\n"));
        using var connection = await BrokeredAsync(gate, DiscoveryHead(), upstream);

        var printed = window.Record.ToString()!;
        var json = System.Text.Json.JsonSerializer.Serialize(window.Record);
        json.ShouldContain("octo/repo"); // the audit identity is kept
        json.ShouldContain(Account);
        foreach (var surface in new[] { printed, json })
        {
            surface.ShouldNotContain(Secret);
            surface.ShouldNotContain($"{Account}:{Secret}");
            surface.ShouldNotContain(Basic(Secret));
        }
    }

    /// <summary>
    /// One GitHub repository in another case, or with one optional <c>.git</c>, is one repository: the classifier normalizes the
    /// audit identity, so repeated requests for it aggregate into a single entry and count the requests.
    /// </summary>
    [Fact]
    public async Task requests_for_one_repository_in_any_case_or_with_dot_git_aggregate_into_one_entry()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        var upstream = new Egress.StubGitUpstream();
        upstream.Answer(TextResponse("001e# service=git-upload-pack\n"));
        upstream.Answer(TextResponse("0008NAK\n"));
        using var discovery = await BrokeredAsync(gate, DiscoveryHead("/Octo/Repo.git/info/refs?service=git-upload-pack"), upstream);
        using var upload = await BrokeredAsync(gate, UploadPackHead(4), upstream, body: "want");

        window.Record.GitUses.ShouldBe([new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.Fetch, 2)]);
    }

    /// <summary>A push and a fetch of one repository are two entries: the operation is part of the audit identity.</summary>
    [Fact]
    public async Task a_push_and_a_fetch_of_one_repository_are_two_entries()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        var upstream = new Egress.StubGitUpstream();
        upstream.Answer(TextResponse("001e# service=git-upload-pack\n"));
        upstream.Answer(TextResponse("0010unpack ok\n"));
        using var discovery = await BrokeredAsync(gate, DiscoveryHead(), upstream);
        using var push = await BrokeredAsync(gate, ReceivePackHead(4), upstream, body: "done");

        window.Record.GitUses.ShouldBe(
        [
            new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.Fetch, 1),
            new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.Push, 1),
        ]);
    }

    /// <summary>
    /// The bound: at most 32 unique entries per command, counted the same way as the host rows - the 33rd and 34th unique entries
    /// raise the overflow count, a repeat of an omitted entry does not count twice, and a repeat of a kept entry raises its count.
    /// </summary>
    [Fact]
    public async Task the_thirty_third_unique_entry_is_counted_as_overflow_and_never_kept()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        using var connection = gate.Register(Egress.EgressHarness.Person);
        connection.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        connection.Open().ShouldBe(EgressAnswer.Ok);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{Host}/octocat/repo-00/info/refs");
        connection.Sign(request).ShouldBeTrue();

        for (var i = 0; i < 32; i++) connection.GitUsed($"octocat/repo-{i:D2}", GitOperation.Fetch);
        connection.GitUsed("octocat/repo-32", GitOperation.Push);
        connection.GitUsed("octocat/repo-32", GitOperation.Push);
        connection.GitUsed("octocat/repo-33", GitOperation.Fetch);

        var record = window.Record;
        record.GitUses.ShouldBe([.. Enumerable.Range(0, 32).Select(i =>
            new GitUse(Kind.Id, id, Account, $"octocat/repo-{i:D2}", GitOperation.Fetch, 1))]);
        record.MoreGitUses.ShouldBe(2);

        connection.GitUsed("octocat/repo-00", GitOperation.Fetch);
        window.Record.GitUses.Single(u => u.Repository == "octocat/repo-00")
            .ShouldBe(new GitUse(Kind.Id, id, Account, "octocat/repo-00", GitOperation.Fetch, 2));
        window.Record.GitUses.Count.ShouldBe(32);
        window.Record.MoreGitUses.ShouldBe(2);
    }

    /// <summary>The five operations are each their own entry, and a request that names no repository is kept with an empty one.</summary>
    [Fact]
    public async Task the_five_operations_aggregate_apart_and_no_repository_is_kept_as_empty()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        using var connection = gate.Register(Egress.EgressHarness.Person);
        connection.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        connection.Open().ShouldBe(EgressAnswer.Ok);

        foreach (var operation in Enum.GetValues<GitOperation>())
        {
            connection.GitUsed("octo/repo", operation);
            connection.GitUsed("octo/repo", operation);
            connection.GitUsed(null, operation);
        }

        window.Record.GitUses.ShouldBe(
        [
            new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.Fetch, 2),
            new GitUse(Kind.Id, id, Account, "", GitOperation.Fetch, 1),
            new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.Push, 2),
            new GitUse(Kind.Id, id, Account, "", GitOperation.Push, 1),
            new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.ApiRead, 2),
            new GitUse(Kind.Id, id, Account, "", GitOperation.ApiRead, 1),
            new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.ApiWrite, 2),
            new GitUse(Kind.Id, id, Account, "", GitOperation.ApiWrite, 1),
            new GitUse(Kind.Id, id, Account, "octo/repo", GitOperation.GraphQl, 2),
            new GitUse(Kind.Id, id, Account, "", GitOperation.GraphQl, 1),
        ]);
        window.Record.MoreGitUses.ShouldBe(0);
    }

    /// <summary>The bound holds for an API's entries as for Git's: the 33rd unique one is counted, never kept.</summary>
    [Fact]
    public async Task the_thirty_third_unique_api_entry_is_overflow()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        using var connection = gate.Register(Egress.EgressHarness.Person);
        connection.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        connection.Open().ShouldBe(EgressAnswer.Ok);

        for (var i = 0; i < 31; i++) connection.GitUsed($"octo/repo-{i:D2}", GitOperation.ApiRead);
        connection.GitUsed(null, GitOperation.GraphQl);
        connection.GitUsed(null, GitOperation.ApiWrite);
        connection.GitUsed(null, GitOperation.ApiWrite);

        window.Record.GitUses.Count.ShouldBe(32);
        window.Record.GitUses[^1].Operation.ShouldBe(GitOperation.GraphQl);
        window.Record.MoreGitUses.ShouldBe(1);
    }

    /// <summary>
    /// The insertion point: a request the gate could not sign - a revocation that landed at the pre-sign seam - is never sent
    /// upstream and records no attempt. Recording before Sign would keep an entry for a request no credential ever touched.
    /// </summary>
    [Fact]
    public async Task a_request_the_gate_could_not_sign_records_no_git_use_and_reaches_no_upstream()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        var upstream = new Egress.StubGitUpstream
        {
            Created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            HoldCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var connection = gate.Register(Egress.EgressHarness.Person);
        connection.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = new GitHttpBroker(upstream, TimeProvider.System).ServeAsync(pair.Served, connection, TimeSpan.FromMinutes(1),
            CancellationToken.None);
        await pair.Peer.WriteAsync(DiscoveryHead());
        pair.PeerDone();

        await upstream.Created.Task.WaitAsync(TimeSpan.FromSeconds(10)); // parked between validation and signing
        gate.CutConnection(id);
        upstream.HoldCreate.SetResult();
        await ReadToEndAsync(pair.Peer);
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        using (connection) { }

        window.Record.GitUses.ShouldBeEmpty();
        window.Record.MoreGitUses.ShouldBe(0);
        upstream.Requests.ShouldBeEmpty();
    }

    /// <summary>A head the classifier refuses is answered 403 before any signing: there is no attempt to record.</summary>
    [Fact]
    public async Task a_disallowed_request_records_no_git_use_and_reaches_no_upstream()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        var upstream = new Egress.StubGitUpstream();
        using var connection = await BrokeredAsync(gate, NotAllowlistedHead(), upstream);

        window.Record.GitUses.ShouldBeEmpty();
        window.Record.MoreGitUses.ShouldBe(0);
        upstream.Requests.ShouldBeEmpty();
    }

    /// <summary>
    /// The floor: the console log (one line per host row at the window's close) and the model's Network line keep their existing
    /// host/port/verdict form - the repository and account never appear on either.
    /// </summary>
    [Fact]
    public async Task the_console_log_and_the_models_network_line_never_hold_the_repository_or_account()
    {
        var log = new Egress.RecordingLogger<EgressWindows>();
        var gate = Gate(log);
        var id = Guid.NewGuid();
        var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            ResolvedGit(id, Secret), CancellationToken.None);
        var upstream = new Egress.StubGitUpstream();
        upstream.Answer(TextResponse("001e# service=git-upload-pack\n"));
        using (var connection = await BrokeredAsync(gate, DiscoveryHead(), upstream))
        {
        }

        window.Dispose(); // the close logs the record, one line per host row

        var line = NetworkLine.Of(window.Record);
        line.ShouldContain("git.audit.test:443");
        line.ShouldNotContain("octo/repo");
        line.ShouldNotContain(Account);
        var logged = string.Join("\n", log.Messages());
        logged.ShouldNotContain("octo/repo");
        logged.ShouldNotContain(Account);
        logged.ShouldNotContain(Secret);
    }

    /// <summary>A Git provider with every knob at its canonical value, as the window tests build one.</summary>
    private sealed class GitKind : IGitConnectionKind
    {
        public string Id => "git";
        public string DisplayName => "";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => [Host];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => Host;
        public string HttpsRemotePrefix => $"https://{Host}/";
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }
}
