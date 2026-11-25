using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Marten;
using Meshstead.Connections;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Seal;

/// <summary>
/// The real-Git half of the credential-brokered Git contract, on containers: the real sandbox service on this machine's rootless
/// Podman (<see cref="RealSandbox"/>), the workspace's socket and forwarder, and the core's own <see cref="EgressListener"/> and
/// <see cref="GitBrokerRig"/> standing in for the hosted gate - the production broker with the production guarded upstream transport,
/// against a loopback <c>github.com</c> smart-HTTP fixture (<see cref="TestGitServer"/>). The person connects GitHub in Settings (the
/// test host's scripted API arm answers the account check); every command then runs as the person's own <c>!tool terminal</c> turn, so
/// the window, the resolver, the lease and the run's Git environment are the production ones. Nothing reaches the internet. The rows
/// need rootless Podman and fail without it, as <see cref="WorkspaceEndToEndTests"/>'s do.
/// </summary>
public sealed class GitBrokerNetwork : IAsyncLifetime
{
    public GitBrokerRig Rig { get; private set; } = null!;
    public RealSandbox Sandbox { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Rig = await GitBrokerRig.StartAsync(GitSandboxContract.Account, GitSandboxContract.Token);
        Sandbox = new RealSandbox { EgressCore = Rig.Address };
        await Sandbox.InitializeAsync();
    }

    /// <summary>The gate over the test host's own <see cref="EgressWindows"/>: the windows <c>CommandRun</c> opens decide under it.</summary>
    public void Serve(IServiceProvider host) => Rig.Serve(host.GetRequiredService<EgressWindows>());

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Sandbox is not null) await Sandbox.DisposeAsync();
        }
        finally
        {
            if (Rig is not null) await Rig.DisposeAsync();
        }
    }
}

[Collection("meshstead")]
public sealed class GitWorkspaceNetworkTests(MeshsteadFixture f, GitBrokerNetwork net) : IClassFixture<GitBrokerNetwork>, IAsyncLifetime
{
    private const string Brokered =
        @"^Network: github\.com:443 ↓ [\d.]+ [KMG]?B ↑ [\d.]+ [KMG]?B( \(\d+ connections\))?$";

    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        f.Sandbox.Use(net.Sandbox.Client);
        net.Serve(f.Host.Services);
    }

    public async ValueTask DisposeAsync() => await f.ResetAsync();

    /// <summary>The person's own workspace through their private chat with jules, with GitHub connected in Settings for them.</summary>
    private async Task<ChatWorkspace> ConnectedWorkspaceAsync()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await ConnectAsync(fam.Jeff, """{"login": "octocat"}""");
        return new ChatWorkspace(f, fam, net);
    }

    /// <summary>The person connects GitHub in Settings, whose API answers <paramref name="user"/> for the token.</summary>
    private async Task ConnectAsync(Guid person, string user, string token = GitSandboxContract.Token)
    {
        f.GitHubApi.Answer("/user", 200, user);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(new { secret = token }).ToUrl("/api/me/git/connections/github");
            s.StatusCodeShouldBe(200);
        });
    }

    private async Task<Connection> ConnectionOfAsync(Guid person)
    {
        await using var q = f.Query();
        return await q.Query<Connection>().Where(c => c.Owner == person && c.Kind == "github").SingleAsync();
    }

    private const string Octocat = """{"login": "octocat", "id": 583231}""";
    private const string OctocatEmail = "583231+octocat@users.noreply.github.com";

    // ---------------------------------------------------------------- gh (GhSandboxContract)

    [Fact]
    public async Task gh_asks_opens_and_reads_a_pull_request_signed_by_the_core()
    {
        await using var ws = await ConnectedWorkspaceAsync();
        await GhSandboxContract.PullRequestsAsync(ws, net.Rig.Server);
    }

    [Fact]
    public async Task a_redirected_log_download_arrives_whole_and_the_other_host_sees_no_credential()
    {
        await using var ws = await ConnectedWorkspaceAsync();
        await GhSandboxContract.LogDownloadAsync(ws, net.Rig.Server);
    }

    [Fact]
    public async Task a_release_upload_arrives_whole()
    {
        await using var ws = await ConnectedWorkspaceAsync();
        await GhSandboxContract.ReleaseUploadAsync(ws, net.Rig.Server);
    }

    [Fact]
    public async Task a_script_through_the_proxy_is_signed_and_one_over_its_own_tls_is_not()
    {
        await using var ws = await ConnectedWorkspaceAsync();
        await GhSandboxContract.ProxyIsSignedAndTlsIsNotAsync(ws, net.Rig.Server);
    }

    [Fact]
    public async Task no_form_of_the_token_is_in_either_persons_guest_and_the_placeholder_is_one_constant()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await ConnectAsync(fam.Jeff, Octocat);
        await ConnectAsync(fam.Amanda, """{"login": "hubot", "id": 7}""", TestGitHubApi.SecondToken);
        var room = await f.PrivateRoomAsync(fam.Amanda);
        await using var hers = await DirectAsync(fam.Amanda, room, await f.StartThreadAsync(fam.Amanda, room), [fam.Amanda]);
        await using var his = await DirectAsync(fam.Jeff, fam.PJ, fam.PJThread, [fam.Jeff]);
        await GhSandboxContract.TokenNowhereInTheGuestAsync([his, hers], net.Rig.Server);
    }

    [Fact]
    public async Task with_no_connection_gh_and_git_are_told_where_a_person_connects_one_and_a_public_clone_works()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await using var ws = new ChatWorkspace(f, fam, net);
        var hidden = await GhSandboxContract.NotConnectedAsync(ws, net.Rig.Server);
        hidden.Output.Split('\n')[2].ShouldBe(CommandRun.GitNotAvailable, hidden.Output);
    }

    [Fact]
    public async Task a_connection_that_cannot_be_used_is_refused_with_where_to_reconnect()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await ConnectAsync(fam.Jeff, Octocat);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            // An edit behind the store's back: the sealed secret no longer opens for the record.
            session.QueueSqlCommand($"update {f.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_connection set data = jsonb_set(data, '{{Account}}', '\"edited\"') where id = ?",
                (await ConnectionOfAsync(fam.Jeff)).Id);
            await session.SaveChangesAsync();
        }
        await using var ws = new ChatWorkspace(f, fam, net);
        await GhSandboxContract.UnavailableAsync(ws, net.Rig.Server);
    }

    [Fact]
    public async Task two_peoples_commands_at_once_in_a_shared_room_are_refused_and_each_alone_commits_as_its_person()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await ConnectAsync(fam.Jeff, Octocat);
        await ConnectAsync(fam.Amanda, """{"login": "hubot", "id": 7}""", TestGitHubApi.SecondToken);
        await using var his = await DirectAsync(fam.Jeff, fam.G, fam.GThread, [fam.Jeff, fam.Amanda]);
        await using var hers = await DirectAsync(fam.Amanda, fam.G, await f.StartThreadAsync(fam.Amanda, fam.G), [fam.Jeff, fam.Amanda]);
        await GhSandboxContract.TwoPeopleAtOnceAsync(his, hers, OctocatEmail, "7+hubot@users.noreply.github.com", net.Rig.Server);
    }

    [Fact]
    public async Task a_connection_removed_mid_download_ends_it_incomplete()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await ConnectAsync(fam.Jeff, Octocat);
        var id = (await ConnectionOfAsync(fam.Jeff)).Id;
        await using var ws = await DirectAsync(fam.Jeff, fam.PJ, fam.PJThread, [fam.Jeff]);
        await GhSandboxContract.RemovedMidDownloadAsync(ws, net.Rig.Server, () => f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/me/git/connections/{id}");
            s.StatusCodeShouldBe(204);
        }));
    }

    [Fact]
    public async Task a_commit_carries_the_connections_identity()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await ConnectAsync(fam.Jeff, Octocat);
        // Amanda's GitHub answers no account number, so her connection has no identity.
        await ConnectAsync(fam.Amanda, """{"login": "hubot"}""");
        var room = await f.PrivateRoomAsync(fam.Amanda);
        await using var his = await DirectAsync(fam.Jeff, fam.PJ, fam.PJThread, [fam.Jeff]);
        await using var hers = await DirectAsync(fam.Amanda, room, await f.StartThreadAsync(fam.Amanda, room), [fam.Amanda]);
        await GhSandboxContract.CommitIdentityAsync(his, hers, "octocat", OctocatEmail);
    }

    private async Task<DirectWorkspace> DirectAsync(Guid person, Guid room, Guid thread, Guid[] audience)
    {
        await using var q = f.Query();
        var org = (await q.LoadAsync<ConversationThread>(thread)).ShouldNotBeNull().OrgId;
        return new DirectWorkspace(f, net, org, person, room, thread, audience);
    }

    [Fact]
    public async Task a_connected_workspace_clones_pushes_pulls_and_follows_a_rename_through_the_broker()
    {
        await using var ws = await ConnectedWorkspaceAsync();
        var x = await GitSandboxContract.ClonePushPullRedirectAsync(ws, net.Rig.Server);

        // The chat's own Network line records the brokered exchange under the provider's host, before any of the command's text.
        NetworkLineOf(x.Cloned).ShouldMatch(Brokered, x.Cloned.Output);
        NetworkLineOf(x.Push).ShouldMatch(Brokered, x.Push.Output);
        NetworkLineOf(x.NegotiationFetch).ShouldMatch(Brokered, x.NegotiationFetch.Output);
        NetworkLineOf(x.Pull).ShouldMatch(Brokered, x.Pull.Output);
        NetworkLineOf(x.RedirectFetch).ShouldMatch(Brokered, x.RedirectFetch.Output);
    }

    [Fact]
    public async Task a_public_repository_clones_anonymously_with_no_connection()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await using var ws = new ChatWorkspace(f, fam, net);
        await GitSandboxContract.PublicCloneAnonymouslyAsync(ws, net.Rig.Server);
    }

    [Fact]
    public async Task an_unrelated_plain_http_request_is_refused_while_the_provider_is_connected()
    {
        await using var ws = await ConnectedWorkspaceAsync();
        var asked = await GitSandboxContract.UnrelatedPlainHttpRefusedAsync(ws, net.Rig.Server);
        NetworkLineOf(asked).ShouldBe(
            $"Network: {TestGitServer.Host}:443 refused: the request is not an allowlisted Git smart-HTTP operation", asked.Output);
    }

    [Fact]
    public async Task a_truncated_upstream_response_fails_real_git_and_curl_through_the_relay()
    {
        await using var ws = await ConnectedWorkspaceAsync();
        var (fetch, _) = await GitSandboxContract.TruncatedUpstreamFailsAsync(ws, net.Rig.Server);
        NetworkLineOf(fetch).ShouldMatch(Brokered, fetch.Output);
    }

    [Fact]
    public async Task no_part_of_the_connection_credential_reaches_the_guest_the_logs_or_any_record()
    {
        await using var ws = await ConnectedWorkspaceAsync();
        await GitSandboxContract.CredentialReachesNothingAsync(ws, net.Rig.Server);
    }

    /// <summary>A terminal result's Network line: the line right after the exit line.</summary>
    private static string NetworkLineOf(GitSandboxContract.Result result)
    {
        var lines = result.Output.Split('\n');
        lines.Length.ShouldBeGreaterThanOrEqualTo(2, result.Output);
        return lines[1];
    }

    /// <summary>
    /// <see cref="GitSandboxContract.IWorkspace"/> over the production command run (<see cref="CommandRun.RunAsync"/>: the window, the
    /// resolver, the lease and the run's environment are the production ones) as one person in one room, with no chat turn around it, so two
    /// people's commands can be held open together. The output is the whole tool result, as the model would get it.
    /// </summary>
    private sealed class DirectWorkspace(MeshsteadFixture f, GitBrokerNetwork net, Guid org, Guid person, Guid room, Guid thread, Guid[] audience)
        : GitSandboxContract.IWorkspace, IAsyncDisposable
    {
        private readonly SpanCapture _spans = new();

        public async Task<GitSandboxContract.Result> RunAsync(string command, int seconds = 300)
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            var speaker = new PersonId(person);
            var ctx = new TurnContext(new OrgId(org), new RoomId(room), new ThreadId(thread), speaker, audience.Select(a => new PersonId(a)).ToHashSet(),
                new AgentId("jules"), ActingAgent: null, [Initiators.Person(speaker)], new TurnId(Guid.NewGuid()));
            var result = await CommandRun.RunAsync(ctx, scope.ServiceProvider, command, null, seconds, CancellationToken.None);
            result.Outcome.ShouldBe(ToolOutcome.Succeeded, result.Content);
            return new(int.Parse(result.Content.Split('\n')[0]["exit ".Length..]), result.Content);
        }

        public IReadOnlyList<string> CoreLogs() => [.. net.Rig.LoggedText, .. f.Logs.Entries, .. net.Sandbox.SandboxLogs.Entries];

        public IReadOnlyList<string> RunRequests() => [.. f.Sandbox.Runs.Select(ChatWorkspace.Serialize)];

        public IReadOnlyList<string> Spans() => _spans.Captured;

        public ValueTask DisposeAsync()
        {
            _spans.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary><see cref="GitSandboxContract.IWorkspace"/> over the person's real chat turns: each command is one <c>!tool terminal</c>
    /// call, waited out; the output is the whole tool result (exit line, the core's Network line, then what the command printed), so
    /// the contract's scans judge exactly what the model and the person can see. The run requests the core sent the sandbox (the
    /// fixture's FakeSandbox records them even while a real client serves them) and every completed span the host produced join the
    /// scanned sinks, along with the sandbox service's own logs.</summary>
    private sealed class ChatWorkspace(MeshsteadFixture f, Family fam, GitBrokerNetwork net) : GitSandboxContract.IWorkspace, IAsyncDisposable
    {
        /// <summary>Every completed Activity the host produces while a row runs: the span sink the contract scans.</summary>
        private readonly SpanCapture _spans = new();

        public async Task<GitSandboxContract.Result> RunAsync(string command, int seconds = 300)
        {
            var text = $"!tool terminal {JsonSerializer.Serialize(new { command })}";
            await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(seconds + 60)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Json(new { text }).ToUrl($"/api/threads/{fam.PJThread}/messages");
                    s.StatusCodeShouldBe(202);
                })));
            var events = await f.ThreadEventsAsync(fam.PJThread);
            var turn = events.OfType<TurnStarted>().Last().TurnId;
            var tool = events.OfType<ToolCallCompleted>().Where(c => c.TurnId == turn).ShouldHaveSingleItem();
            tool.Outcome.ShouldBe(ToolOutcome.Succeeded, tool.Content);
            var lines = tool.Content.Split('\n');
            lines.Length.ShouldBeGreaterThanOrEqualTo(2, tool.Content);
            return new(int.Parse(lines[0]["exit ".Length..]), tool.Content);
        }

        public IReadOnlyList<string> CoreLogs() =>
            [.. net.Rig.LoggedText, .. f.Logs.Entries, .. net.Sandbox.SandboxLogs.Entries];

        public IReadOnlyList<string> RunRequests() => [.. f.Sandbox.Runs.Select(Serialize)];

        /// <summary>The run request field by field, list elements included: a record's own ToString renders list properties as
        /// their type name only, which would hide a credential riding a descriptor.</summary>
        internal static string Serialize((string Workspace, RunRequest Request) run)
        {
            var request = run.Request;
            var transports = request.GitTransports is null ? "none"
                : string.Join("|", request.GitTransports.Select(t => 
                    $"{{kind={t.Kind},host={t.Host},signed={string.Join("+", t.SignedHosts ?? [])},name={t.CommitName},email={t.CommitEmail}}}"));
            return $"workspace={run.Workspace}; command={request.Command}; stdin={request.Stdin ?? "none"};"
                + $" timeoutSeconds={request.TimeoutSeconds}; checkpoint={request.Checkpoint ?? "none"};"
                + $" commandSeconds={request.CommandSeconds?.ToString() ?? "none"}; gitTransports={transports}";
        }

        public IReadOnlyList<string> Spans() => _spans.Captured;

        public ValueTask DisposeAsync()
        {
            _spans.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Captures every activity the host produces while a command runs, as text with its tags and events.</summary>
    private sealed class SpanCapture : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly ConcurrentBag<string> _captured = [];

        public SpanCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            };
            _listener.ActivityStopped += activity =>
            {
                var text = new StringBuilder(activity.OperationName);
                foreach (var (key, value) in activity.Tags) text.Append(' ').Append(key).Append('=').Append(value);
                foreach (var e in activity.Events)
                {
                    text.Append(' ').Append(e.Name);
                    foreach (var (key, value) in e.Tags) text.Append(' ').Append(key).Append('=').Append(value);
                }
                _captured.Add(text.ToString());
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<string> Captured => [.. _captured];

        public void Dispose() => _listener.Dispose();
    }
}
