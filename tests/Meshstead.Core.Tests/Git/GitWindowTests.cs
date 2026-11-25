using System.Net.Http.Headers;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The gate's Git admission and leases (credential-brokered Git, Task 5): a broker (plain-http) request to a registered Git
/// provider's host is admitted only when every open window of the workspace carries a live lease for the same connection id,
/// and the credential is attached by <see cref="EgressConnection.Sign"/> under the gate, atomically with respect to revocation.
/// A still-resolving window makes the credential ambiguous; windows with no descriptor at all keep today's plain-http refusal;
/// all-unavailable descriptors refuse GitUnavailable; a lease that arrives after its id was cut is disposed and unavailable.
/// </summary>
public sealed class GitWindowTests
{
    private static readonly GitKind Kind = new();
    private const string Host = "git.example.test";
    private const string Account = "octocat";

    private static EgressWindows Gate() => Gate(new Egress.Policies { Policy = new(OrgOn: true) });

    private static EgressWindows Gate(Egress.Policies policies) =>
        new(policies, null, null, null, new GitProviderCatalog([Kind]));

    private static Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> Resolved(params GitTransportOption[] options) =>
        _ => Task.FromResult<IReadOnlyList<GitTransportOption>>(options);

    private static GitTransportOption Lease(string secret, Guid id) =>
        new(new(Kind.Id, Host), Kind, id, new GitConnectionLease(Kind, id, Account, secret));

    private static GitTransportOption Unavailable(Guid id) => new(new(Kind.Id, Host), Kind, id, null);

    [Fact]
    public async Task two_commands_with_one_connection_admit_and_the_first_live_lease_signs()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var a = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("first-secret", id)), CancellationToken.None);
        using var b = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("second-secret", id)), CancellationToken.None);
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        c.Open().ShouldBe(EgressAnswer.Ok);

        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{Host}/octo/repo/info/refs");
        c.Sign(request).ShouldBeTrue();
        request.Headers.Authorization.ShouldBe(new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{Account}:first-secret"))));
        a.GitTransports.ShouldBe([new GitTransport(Kind.Id, Host)]);
        b.GitTransports.ShouldBe([new GitTransport(Kind.Id, Host)]);
    }

    [Fact]
    public async Task a_command_window_that_closes_leaves_the_other_same_id_window_signing()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var a = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("closing-secret", id)), CancellationToken.None);
        using var b = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("staying-secret", id)), CancellationToken.None);
        using var c = gate.Register(Egress.EgressHarness.Person);
        c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        c.Open().ShouldBe(EgressAnswer.Ok);

        a.Dispose();
        c.Cut.IsCancellationRequested.ShouldBeFalse();

        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{Host}/octo/repo/info/refs");
        c.Sign(request).ShouldBeTrue();
        request.Headers.Authorization.ShouldBe(new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{Account}:staying-secret"))));
    }

    [Fact]
    public async Task concurrent_commands_with_different_connection_ids_are_ambiguous()
    {
        var gate = Gate();
        using var a = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("one-secret", Guid.NewGuid())), CancellationToken.None);
        using var b = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("two-secret", Guid.NewGuid())), CancellationToken.None);
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitAmbiguous));
    }

    [Fact]
    public async Task a_still_resolving_window_makes_git_ambiguous_until_it_resolves()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var resolving = new TaskCompletionSource<IReadOnlyList<GitTransportOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            _ => resolving.Task, CancellationToken.None);
        // The org policy has arrived (the policy read completes at once); only the Git transports still resolve. GitAmbiguous
        // is the pending refusal here - a window still reading its org policy is Off, pinned by its own row below.
        using (var c = gate.Register(Egress.EgressHarness.Person))
            c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitAmbiguous));

        using var ready = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("ready-secret", id)), CancellationToken.None);
        using (var c = gate.Register(Egress.EgressHarness.Person))
            c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitAmbiguous));

        resolving.SetResult([]);
        using var resolved = await opening;
        using var c2 = gate.Register(Egress.EgressHarness.Person);
        c2.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitAmbiguous));
    }

    [Fact]
    public async Task a_window_with_no_descriptor_next_to_a_connected_one_is_ambiguous()
    {
        var gate = Gate();
        using var anonymous = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(), CancellationToken.None);
        using var connected = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("connected-secret", Guid.NewGuid())), CancellationToken.None);
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitAmbiguous));
    }

    [Fact]
    public async Task commands_with_no_git_descriptor_keep_todays_plain_http_refusal()
    {
        var gate = Gate();
        using var a = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private, CancellationToken.None);
        using var b = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private, CancellationToken.None);
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.HttpNotOpen));
    }

    [Fact]
    public async Task commands_whose_descriptors_are_all_unavailable_refuse_git_unavailable()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var a = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Unavailable(id)), CancellationToken.None);
        using var b = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Unavailable(id)), CancellationToken.None);
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitUnavailable));
    }

    [Fact]
    public async Task a_git_request_is_refused_at_the_workspace_open_limit_and_never_dials()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("limited-secret", id)), CancellationToken.None);
        using var open = gate.Register(Egress.EgressHarness.Person);
        open.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 1).ShouldBeNull();
        open.Open().ShouldBe(EgressAnswer.Ok);
        using var c = gate.Register(Egress.EgressHarness.Person);

        var verdict = c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 1);

        // The intersection replaces the plain-http refusal, where the open limit sat; the limit is reapplied: the workspace
        // already has its one open connection, so the Git request is refused and never starts dialling.
        verdict.ShouldBe(EgressAnswer.No(EgressRefusal.TooMany, 1));
        c.Stage.ShouldBe(EgressWindows.Stage.Refused);
        open.End.ShouldBeNull();
    }

    [Fact]
    public async Task a_window_still_reading_its_policy_keeps_the_off_refusal_not_git_ambiguous()
    {
        var policies = new Egress.Policies { Policy = new(OrgOn: true) };
        var gate = Gate(policies);
        policies.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("held-secret", Guid.NewGuid())), CancellationToken.None);
        try
        {
            // The policy read is held: the window has not arrived, so the refusal is Off - the Git-pending refusal
            // (GitAmbiguous) applies only after the org policy arrived, while the Git transports resolve.
            using var c = gate.Register(Egress.EgressHarness.Person);
            c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.Off));
        }
        finally
        {
            policies.Hold.SetResult();
        }
        using var window = await opening;
    }

    [Fact]
    public async Task a_lease_arriving_after_its_revocation_is_disposed_and_unavailable()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var lease = new GitConnectionLease(Kind, id, Account, "late-secret");
        var resolving = new TaskCompletionSource<IReadOnlyList<GitTransportOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            _ => resolving.Task, CancellationToken.None);

        gate.CutConnection(id);
        resolving.SetResult([new GitTransportOption(new(Kind.Id, Host), Kind, id, lease)]);
        using var window = await opening;

        lease.Live.ShouldBeFalse();
        window.GitTransports.ShouldBe([new GitTransport(Kind.Id, Host)]);
        using var c = gate.Register(Egress.EgressHarness.Person);
        c.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitUnavailable));
    }

    [Fact]
    public async Task cutting_a_connection_id_cuts_its_open_and_dialling_connections()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        using var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            Resolved(Lease("live-secret", id)), CancellationToken.None);
        var open = gate.Register(Egress.EgressHarness.Person);
        open.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        open.Open().ShouldBe(EgressAnswer.Ok);
        var dialling = gate.Register(Egress.EgressHarness.Person);
        dialling.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBeNull();

        gate.CutConnection(id);

        open.Cut.IsCancellationRequested.ShouldBeTrue();
        open.End.ShouldBe(EgressEnd.ConnectionRevoked);
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{Host}/octo/repo/info/refs");
        open.Sign(request).ShouldBeFalse();
        request.Headers.Authorization.ShouldBeNull();
        dialling.Open().ShouldBe(EgressAnswer.No(EgressRefusal.GitUnavailable));
        using (var next = gate.Register(Egress.EgressHarness.Person))
            next.Admit(EgressKind.Http, Host, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitUnavailable));
    }

    [Fact]
    public async Task closing_the_last_window_disposes_its_lease()
    {
        var gate = Gate();
        var id = Guid.NewGuid();
        var lease = new GitConnectionLease(Kind, id, Account, "window-secret");
        var window = await gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
            _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([new GitTransportOption(new(Kind.Id, Host), Kind, id, lease)]),
            CancellationToken.None);
        lease.Live.ShouldBeTrue();
        window.GitTransports.ShouldBe([new GitTransport(Kind.Id, Host)]);

        window.Dispose();

        lease.Live.ShouldBeFalse();
        window.GitTransports.ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- API hosts (gh in the workspace, Task 3)

    private static readonly ApiKind Api = new("api-git", "git.api.test", "api.example.test", "uploads.example.test");
    private const string ApiHost = "api.example.test";
    private const string Secret = "api-secret-0123456789";
    private static readonly string Basic = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{Account}:{Secret}"));

    private static EgressWindows ApiGate() =>
        new(new Egress.Policies { Policy = new(OrgOn: true) }, null, null, null, new GitProviderCatalog([Api]));

    private static GitTransportOption ApiLease(Guid id, string[]? signs = null) =>
        new(new(Api.Id, Api.GitHost), Api, id, new GitConnectionLease(Api, id, Account, Secret), signs ?? [.. Api.ApiHosts]);

    private static Task<EgressWindow> ApiWindow(EgressWindows gate, params GitTransportOption[] options) =>
        gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private, Resolved(options), CancellationToken.None);

    [Theory]
    [InlineData("two windows with the same connection", "admitted")]
    [InlineData("two windows with different connections", "GitAmbiguous")]
    [InlineData("a connection that does not sign the host", "GitUnavailable")]
    public async Task an_api_host_is_admitted_under_the_same_intersection(string windows, string expected)
    {
        var gate = ApiGate();
        var id = Guid.NewGuid();
        GitTransportOption[][] open = windows switch
        {
            "two windows with the same connection" => [[ApiLease(id)], [ApiLease(id)]],
            "two windows with different connections" => [[ApiLease(id)], [ApiLease(Guid.NewGuid())]],
            "a connection that does not sign the host" => [[ApiLease(id, ["uploads.example.test"])]],
            _ => throw new ArgumentOutOfRangeException(nameof(windows)),
        };
        foreach (var options in open) await ApiWindow(gate, options);
        using var c = gate.Register(Egress.EgressHarness.Person);

        var verdict = c.Admit(EgressKind.Http, "API.example.test", 443, overRate: false, maxOpen: 64);

        (verdict is null ? "admitted" : verdict.Refused.ToString()).ShouldBe(expected);
        c.AdmittedHost.ShouldBe(expected == "admitted" ? ApiHost : null);
        (c.Git is not null).ShouldBe(expected == "admitted");
        if (expected == "admitted") c.Open().ShouldBe(EgressAnswer.Ok);
    }

    [Theory]
    [InlineData("the admitted host", "https://api.example.test/user?x=1", true)]
    [InlineData("another host", "https://evil.example.test/user", false)]
    [InlineData("plain http", "http://api.example.test/user", false)]
    public async Task sign_attaches_bearer_only_to_an_api_host_the_option_signs(string target, string uri, bool signs)
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = AdmittedApi(gate);

        Signed(c, uri).ShouldBe(signs ? $"Bearer {Secret}" : "refused", target);
    }

    [Theory]
    [InlineData("the Git host", "https://git.api.test/octo/repo/info/refs", true)]
    [InlineData("another host", "https://evil.example.test/octo/repo", false)]
    public async Task sign_attaches_basic_only_to_the_git_host(string target, string uri, bool signs)
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = gate.Register(Egress.EgressHarness.Person);
        c.Admit(EgressKind.Http, "git.api.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();
        c.Open().ShouldBe(EgressAnswer.Ok);

        Signed(c, uri).ShouldBe(signs ? $"Basic {Basic}" : "refused", target);
    }

    [Fact]
    public async Task sign_refuses_a_host_one_of_the_open_windows_does_not_sign()
    {
        var gate = ApiGate();
        var id = Guid.NewGuid();
        using var one = await ApiWindow(gate, ApiLease(id));
        using var two = await ApiWindow(gate, ApiLease(id, [ApiHost]));
        using var c = AdmittedApi(gate);

        Signed(c, "https://uploads.example.test/x").ShouldBe("refused");
        Signed(c, $"https://{ApiHost}/user").ShouldBe($"Bearer {Secret}");

        // Once the window that does not sign it has closed, the other one's connection may.
        two.Dispose();
        Signed(c, "https://uploads.example.test/x").ShouldBe($"Bearer {Secret}");
    }

    [Fact]
    public async Task a_hop_counts_for_its_parents_open_commands_alone()
    {
        var gate = ApiGate();
        var id = Guid.NewGuid();
        var first = await ApiWindow(gate, ApiLease(id));
        using var second = await ApiWindow(gate, ApiLease(id));
        using var parent = AdmittedApi(gate);
        first.Dispose();
        using var later = await ApiWindow(gate, ApiLease(Guid.NewGuid()));

        using var hop = parent.RegisterHop();

        hop.Windows.ShouldBe([second]);
        hop.Admit(EgressKind.Http, "uploads.example.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();
        hop.Open().ShouldBe(EgressAnswer.Ok);
        Signed(hop, "https://uploads.example.test/x").ShouldBe($"Bearer {Secret}");
        hop.GitUsed(null, GitOperation.ApiRead);
        second.Record.GitUses.ShouldHaveSingleItem().ConnectionId.ShouldBe(id);
        later.Record.GitUses.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_api_lease_arriving_after_its_revocation_is_unavailable()
    {
        var gate = ApiGate();
        var id = Guid.NewGuid();
        var late = ApiLease(id);
        var resolving = new TaskCompletionSource<IReadOnlyList<GitTransportOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private, _ => resolving.Task, CancellationToken.None);

        gate.CutConnection(id);
        resolving.SetResult([late]);
        using var window = await opening;

        late.Lease!.Live.ShouldBeFalse();
        using var c = gate.Register(Egress.EgressHarness.Person);
        c.Admit(EgressKind.Http, ApiHost, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitUnavailable));
    }

    private static EgressConnection AdmittedApi(EgressWindows gate)
    {
        var c = gate.Register(Egress.EgressHarness.Person);
        c.Admit(EgressKind.Http, ApiHost, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        c.Open().ShouldBe(EgressAnswer.Ok);
        return c;
    }

    /// <summary>The Authorization the gate attached for a request to <paramref name="uri"/>, or <c>refused</c> with none attached.</summary>
    private static string Signed(EgressConnection c, string uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (c.Sign(request)) return request.Headers.Authorization!.ToString();
        request.Headers.Authorization.ShouldBeNull();
        return "refused";
    }

    [Fact]
    public void the_lease_and_its_options_printed_form_hold_no_secret()
    {
        var secret = "top-secret-token-value";
        var id = Guid.NewGuid();
        var lease = new GitConnectionLease(Kind, id, Account, secret);
        var option = new GitTransportOption(new(Kind.Id, Host), Kind, id, lease);

        lease.ToString().ShouldBe($"GitConnectionLease {{ Provider = {Kind.Id}, ConnectionId = {id} }}");
        option.ToString().ShouldBe(
            $"GitTransportOption {{ Transport = GitTransport {{ Kind = {Kind.Id}, Host = {Host} }}, " +
            $"Provider = {Kind.Id}, ConnectionId = {id}, Lease = {lease} }}");
        lease.ToString().ShouldNotContain(secret);
        option.ToString().ShouldNotContain(secret);
    }

    /// <summary>A Git provider with every knob at its canonical value, as the catalog tests build one.</summary>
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

    /// <summary>A Git provider that also signs for API hosts.</summary>
    private sealed class ApiKind(string id, string gitHost, params string[] apiHosts) : IGitConnectionKind
    {
        public string Id => id;
        public string DisplayName => "";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => [gitHost, .. apiHosts];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => gitHost;
        public string HttpsRemotePrefix => $"https://{gitHost}/";
        public IReadOnlyList<string> ApiHosts => apiHosts;
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }
}
