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

        var request = new HttpRequestMessage();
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

        var request = new HttpRequestMessage();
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
        var request = new HttpRequestMessage();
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
}
