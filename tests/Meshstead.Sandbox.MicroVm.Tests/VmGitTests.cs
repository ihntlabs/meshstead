using System.Reflection;
using Meshstead.Connections;
using Meshstead.Plugins.GitHub;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Git;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.Logging;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The real-Git half of the credential-brokered Git contract on real KVM microVMs: the same <see cref="GitSandboxContract"/> rows the
/// container suite runs, through a real guest's own proxy, forwarder, vsock socket and the core's real listener/broker
/// (<see cref="GitBrokerRig"/>), against the loopback <c>github.com</c> fixture. The test plays <c>CommandRun</c>'s exact seam: one
/// window per command, opened with the GitHub transport the resolver would return, so the guest's run carries the fixed Git
/// environment (<see cref="GitEnvironment"/>) exactly as a protocol-7 run does. Each row boots a fresh machine under a prefix of
/// its own with the backend pinned to microVMs. Run as the KVM test account (<c>remote-test-vm.sh</c>); without KVM each row skips
/// with the doctor's sentence. Missing <c>git</c> or <c>git http-backend</c> on this host fails the fixture (<see cref="TestGitServer"/>'s
/// own sentence), never an environment skip; no host disk image is ever read.
/// </summary>
[Collection("kvm")]
public sealed class VmGitTests(KvmFixture kvm)
{
    private static readonly Guid Org = Guid.Parse("0f000000-0000-0000-0000-0000000000aa");
    private static readonly Guid Room = Guid.Parse("0e000000-0000-0000-0000-0000000000aa");
    private static readonly Guid Connection = Guid.Parse("0c000000-0000-0000-0000-0000000000aa");

    [Fact]
    public async Task a_connected_workspace_clones_pushes_pulls_and_follows_a_rename_through_the_broker()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(connected: true);
        await GitSandboxContract.ClonePushPullRedirectAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task a_public_repository_clones_anonymously_with_no_connection()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(connected: false);
        await GitSandboxContract.PublicCloneAnonymouslyAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task an_unrelated_plain_http_request_is_refused_while_the_provider_is_connected()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(connected: true);
        await GitSandboxContract.UnrelatedPlainHttpRefusedAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task a_truncated_upstream_response_fails_real_git_and_curl_through_the_relay()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(connected: true);
        await GitSandboxContract.TruncatedUpstreamFailsAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task no_part_of_the_connection_credential_reaches_the_guest_the_logs_or_any_record()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(connected: true);
        await GitSandboxContract.CredentialReachesNothingAsync(row.Workspace, row.Broker.Server);
    }

    // ---------------------------------------------------------------- gh (GhSandboxContract)

    private static readonly string[] Signed = [TestGitServer.ApiHost, TestGitServer.UploadsHost];
    private static readonly Speaker Octocat = new(Connection, Live: true, Signed, "octocat", "583231+octocat@users.noreply.github.com");
    private static readonly Speaker Hubot = new(Guid.Parse("0c000000-0000-0000-0000-0000000000bb"), Live: true, Signed, "hubot", "7+hubot@users.noreply.github.com",
        TestGitHubApi.SecondToken);

    [Fact]
    public async Task gh_asks_opens_and_reads_a_pull_request_signed_by_the_core()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(Octocat);
        await GhSandboxContract.PullRequestsAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task a_redirected_log_download_arrives_whole_and_the_other_host_sees_no_credential()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(Octocat);
        await GhSandboxContract.LogDownloadAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task a_release_upload_arrives_whole()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(Octocat);
        await GhSandboxContract.ReleaseUploadAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task a_script_through_the_proxy_is_signed_and_one_over_its_own_tls_is_not()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(Octocat);
        await GhSandboxContract.ProxyIsSignedAndTlsIsNotAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task no_form_of_the_token_is_in_either_persons_guest_and_the_placeholder_is_one_constant()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(Octocat);
        await GhSandboxContract.TokenNowhereInTheGuestAsync([row.Workspace, row.Another(Hubot, VmRig.NewKey(MachineKind.Person))], row.Broker.Server);
    }

    [Fact]
    public async Task with_no_connection_gh_says_where_a_person_connects_one_and_a_public_clone_works()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync((Speaker?)null);
        await GhSandboxContract.NotConnectedAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task a_connection_that_cannot_be_used_is_refused_with_where_to_reconnect()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(Octocat with { Live = false, Name = null, Email = null });
        await GhSandboxContract.UnavailableAsync(row.Workspace, row.Broker.Server);
    }

    [Fact]
    public async Task two_peoples_commands_at_once_in_a_shared_room_are_refused_and_each_alone_commits_as_its_person()
    {
        kvm.RequireOrSkip();
        var room = VmRig.NewKey(MachineKind.Room);
        await using var row = await RowAsync(Octocat, room);
        await GhSandboxContract.TwoPeopleAtOnceAsync(row.Workspace, row.Another(Hubot, room), Octocat.Email!, Hubot.Email!, row.Broker.Server);
    }

    [Fact]
    public async Task a_connection_removed_mid_download_ends_it_incomplete()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(Octocat);
        await GhSandboxContract.RemovedMidDownloadAsync(row.Workspace, row.Broker.Server, () =>
        {
            row.Windows.CutConnection(Octocat.Connection);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task a_commit_carries_the_connections_identity()
    {
        kvm.RequireOrSkip();
        await using var row = await RowAsync(Octocat);
        var plain = row.Another(Hubot with { Name = null, Email = null }, VmRig.NewKey(MachineKind.Person));
        await GhSandboxContract.CommitIdentityAsync(row.Workspace, plain, Octocat.Name!, Octocat.Email!);
    }

    /// <summary>Whose command a run is: the connection its window leases (or cannot, when not <paramref name="Live"/>), the hosts it signs, and its commit identity.</summary>
    private sealed record Speaker(Guid Connection, bool Live, IReadOnlyList<string>? Signed = null, string? Name = null, string? Email = null,
        string Token = GitSandboxContract.Token);

    /// <summary>A row's live pieces: the broker side, the microVM service, the egress-socket log recorder, and the workspace.</summary>
    private sealed record Row(GitBrokerRig Broker, VmRig Vm, EgressLog Egress, EgressWindows Windows, VmWorkspace Workspace) : IAsyncDisposable
    {
        /// <summary>Another person's commands, in the workspace <paramref name="key"/>.</summary>
        public VmWorkspace Another(Speaker speaker, string key) => new(Vm, Broker, Egress, Windows, key, speaker);

        public async ValueTask DisposeAsync()
        {
            await Vm.DisposeAsync();
            await Broker.DisposeAsync();
        }
    }

    private Task<Row> RowAsync(bool connected) => RowAsync(connected ? new Speaker(Connection, Live: true) : null);

    private async Task<Row> RowAsync(Speaker? speaker, string? key = null)
    {
        var broker = await GitBrokerRig.StartAsync(GitSandboxContract.Account, GitSandboxContract.Token);
        try
        {
            // The egress sockets' own log is a scanned sink: a real recording logger, not the NullLogger other rows use.
            var egress = new EgressLog();
            var vm = await VmRig.KvmAsync(kvm, change: s => s.EgressCore = broker.Address, egressLog: egress);
            try
            {
                var windows = new EgressWindows(new AlwaysOn(),
                    [new EgressTokenSecret(Options.Create(new EgressOptions { Token = SandboxEgressArgs.Token }))],
                    broker.WindowsLog, TimeProvider.System, new GitProviderCatalog([new GitHubKind()]));
                broker.Serve(windows);
                var workspace = new VmWorkspace(vm, broker, egress, windows, key ?? VmRig.NewKey(MachineKind.Person), speaker);
                return new(broker, vm, egress, windows, workspace);
            }
            catch
            {
                await vm.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await broker.DisposeAsync();
            throw;
        }
    }

    /// <summary>The row's switch: the workspace network is on, as a test org leaves it.</summary>
    private sealed class AlwaysOn : IEgressPolicySource
    {
        public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) =>
            Task.FromResult(new EgressPolicy(OrgOn: true));
    }

    /// <summary>
    /// <see cref="GitSandboxContract.IWorkspace"/> over a real microVM: one window per command (the exact call <c>CommandRun</c>
    /// makes), the run's Git environment from the production conversion, and the runner's own answer as the output surface. Each
    /// window resolves a fresh lease, as the production resolver does: a window's close drops the leases it resolved, so a lease
    /// never serves two commands.
    /// </summary>
    private sealed class VmWorkspace : GitSandboxContract.IWorkspace
    {
        private readonly VmRig _vm;
        private readonly GitBrokerRig _broker;
        private readonly EgressLog _egress;
        private readonly EgressWindows _windows;
        private readonly string _key;
        private readonly Speaker? _speaker;
        private readonly List<string> _runRequests = [];

        public VmWorkspace(VmRig vm, GitBrokerRig broker, EgressLog egress, EgressWindows windows, string key, Speaker? speaker)
        {
            _vm = vm;
            _broker = broker;
            _egress = egress;
            _windows = windows;
            _key = key;
            _speaker = speaker;
        }

        public async Task<GitSandboxContract.Result> RunAsync(string command, int seconds = 300)
        {
            var git = _speaker is { } s ? GitEnvironment.For([Transport(s)]) : null;
            using var window = await _windows.OpenAsync(_key, new OrgId(Org), new RoomId(Room), Resolve, CancellationToken.None);
            // argv is a real List: the runner receives what this seam builds, and the m16 canary shapes it in place so the
            // run-request scan must see the change.
            var spec = new RunSpec(_key, new List<string> { "bash", "--noprofile", "--norc", "-c", command }, null,
                TimeSpan.FromSeconds(seconds), 1_000_000, null, ExtraEnvironment: git);
            // The run is recorded after it ends, field by field with every list element: a record's own ToString renders list
            // properties as their type name only, and the runner may shape what it received (the m16 canary mutates argv).
            var run = await _vm.Runner.RunAsync(spec, CancellationToken.None);
            lock (_runRequests)
                _runRequests.Add(
                    $"workspace={spec.Workspace}; argv=[{string.Join("|", spec.Argv)}]; stdin={spec.Stdin ?? "none"};"
                    + $" timeout={spec.Timeout}; maxOutputBytes={spec.MaxOutputBytes}; checkpoint={spec.Checkpoint ?? "none"};"
                    + $" commandLimit={spec.CommandLimit?.ToString() ?? "none"};"
                    + $" extraEnvironment=[{string.Join("|", spec.ExtraEnvironment ?? [])}]");
            return new(run.ExitCode, run.Stdout + run.Stderr);
        }

        private Task<IReadOnlyList<GitTransportOption>> Resolve(CancellationToken ct)
        {
            if (_speaker is not { } s) return Task.FromResult<IReadOnlyList<GitTransportOption>>([]);
            var kind = new GitHubKind();
            var lease = s.Live ? TestLease.Create(kind, s.Connection, GitSandboxContract.Account, s.Token) : null;
            return Task.FromResult<IReadOnlyList<GitTransportOption>>([new(Transport(s), kind, s.Connection, lease, s.Signed)]);
        }

        private static GitTransport Transport(Speaker s) => new("github", TestGitServer.Host, s.Signed, s.Name, s.Email);

        public IReadOnlyList<string> CoreLogs() =>
            [.. _broker.LoggedText, .. _vm.Log.Lines.Select(l => l.Text), .. _egress.Lines.Select(l => l.Text)];

        public IReadOnlyList<string> RunRequests()
        {
            lock (_runRequests) return [.. _runRequests];
        }

        // This suite has no traced turn pipeline: no spans exist to scan. Where spans exist (the Web suite), every captured
        // one is scanned by the same contract.
        public IReadOnlyList<string> Spans() => [];
    }

    /// <summary>Keeps every line the egress sockets log: the proxy-side sink the contract scans on this backend.</summary>
    private sealed class EgressLog : ILogger<EgressSockets>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public IReadOnlyList<(LogLevel Level, string Text)> Lines
        {
            get { lock (_gate) return [.. _lines]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate) _lines.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>
    /// The lease the resolver would build, without a store: <see cref="GitConnectionLease"/>'s constructor is internal (the resolver
    /// owns it) and this project is not in Meshstead.Tools' InternalsVisibleTo. Production stays untouched - the suite's rule is that
    /// a test seam is test-only, never a widening of the production surface - and the constructor's shape is pinned by the Core
    /// suite's lease rows.
    /// </summary>
    private static class TestLease
    {
        private static readonly ConstructorInfo Constructor = typeof(GitConnectionLease)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldHaveSingleItem();

        public static GitConnectionLease Create(IGitConnectionKind provider, Guid connectionId, string account, string secret) =>
            (GitConnectionLease)Constructor.Invoke([provider, connectionId, account, secret]);
    }
}
