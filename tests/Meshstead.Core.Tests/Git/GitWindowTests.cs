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
    private static readonly ApiKind Other = new("other-git", "git.other.test", "api.other.test");
    private const string ApiHost = "api.example.test";
    private const string Secret = "api-secret-0123456789";
    private static readonly string Basic = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{Account}:{Secret}"));

    private static EgressWindows ApiGate() =>
        new(new Egress.Policies { Policy = new(OrgOn: true) }, null, null, null, new GitProviderCatalog([Api, Other]));

    private static GitTransportOption ApiLease(Guid id, string[]? signs = null, ApiKind? kind = null) =>
        new(new((kind ?? Api).Id, (kind ?? Api).GitHost), kind ?? Api, id, new GitConnectionLease(kind ?? Api, id, Account, Secret),
            signs ?? [.. (kind ?? Api).ApiHosts]);

    private static Task<EgressWindow> ApiWindow(EgressWindows gate, params GitTransportOption[] options) =>
        gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private, Resolved(options), CancellationToken.None);

    [Theory]
    [InlineData("one live lease", "admitted")]
    [InlineData("two windows with the same connection", "admitted")]
    [InlineData("two windows with different connections", "GitAmbiguous")]
    [InlineData("a window with the connection and one with none", "GitAmbiguous")]
    [InlineData("a window that signs the host and one of the same connection that does not", "GitAmbiguous")]
    [InlineData("a window with none", "HttpNotOpen")]
    [InlineData("a window with another provider's connection", "HttpNotOpen")]
    [InlineData("an unavailable connection", "GitUnavailable")]
    [InlineData("a connection that does not sign the host", "GitUnavailable")]
    [InlineData("a connection that signs no host", "GitUnavailable")]
    public async Task an_api_host_is_admitted_under_the_same_intersection(string windows, string expected)
    {
        var gate = ApiGate();
        var id = Guid.NewGuid();
        GitTransportOption[][] open = windows switch
        {
            "one live lease" => [[ApiLease(id)]],
            "two windows with the same connection" => [[ApiLease(id)], [ApiLease(id)]],
            "two windows with different connections" => [[ApiLease(id)], [ApiLease(Guid.NewGuid())]],
            "a window with the connection and one with none" => [[ApiLease(id)], []],
            "a window that signs the host and one of the same connection that does not" => [[ApiLease(id)], [ApiLease(id, ["uploads.example.test"])]],
            "a window with none" => [[]],
            "a window with another provider's connection" => [[ApiLease(id, kind: Other)]],
            "an unavailable connection" => [[ApiLease(id) with { Lease = null }]],
            "a connection that does not sign the host" => [[ApiLease(id, ["uploads.example.test"])]],
            "a connection that signs no host" => [[ApiLease(id, [])]],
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

    [Fact]
    public async Task an_api_host_whose_window_still_resolves_is_ambiguous()
    {
        var gate = ApiGate();
        var resolving = new TaskCompletionSource<IReadOnlyList<GitTransportOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = gate.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private, _ => resolving.Task, CancellationToken.None);
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Http, ApiHost, 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.GitAmbiguous));

        resolving.SetResult([]);
        using var window = await opening;
    }

    [Theory]
    [InlineData(80)]
    [InlineData(8443)]
    public async Task an_api_host_on_another_port_is_plain_http(int port)
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Http, ApiHost, port, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.HttpNotOpen));
        c.AdmittedHost.ShouldBeNull();
    }

    [Fact]
    public async Task a_tunnel_to_an_api_host_is_ordinary_egress_and_never_signed()
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Connect, ApiHost, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        c.Open().ShouldBe(EgressAnswer.Ok);

        c.AdmittedHost.ShouldBeNull();
        c.Git.ShouldBeNull();
        Signed(c, $"https://{ApiHost}/user").ShouldBe("refused");
    }

    [Fact]
    public async Task the_git_hosts_admission_names_its_host()
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = gate.Register(Egress.EgressHarness.Person);

        c.Admit(EgressKind.Http, "Git.API.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();

        c.AdmittedHost.ShouldBe("git.api.test");
    }

    [Theory]
    [InlineData("the admitted host", "https://api.example.test/user?x=1", true)]
    [InlineData("the admitted host with its port written", "https://api.example.test:443/user", true)]
    [InlineData("another host the option signs", "https://uploads.example.test/x", true)]
    [InlineData("another host", "https://evil.example.test/user", false)]
    [InlineData("a host that only starts the same", "https://api.example.test.evil.test/user", false)]
    [InlineData("a subdomain", "https://x.api.example.test/user", false)]
    [InlineData("the provider's Git host", "https://git.api.test/octo/repo/info/refs", false)]
    [InlineData("another provider's API host", "https://api.other.test/user", false)]
    [InlineData("plain http", "http://api.example.test/user", false)]
    [InlineData("plain http on 443", "http://api.example.test:443/user", false)]
    [InlineData("another port", "https://api.example.test:8443/user", false)]
    [InlineData("userinfo", "https://user@api.example.test/user", false)]
    [InlineData("no target", null, false)]
    [InlineData("a path alone", "/user", false)]
    public async Task sign_attaches_bearer_only_to_an_api_host_the_option_signs(string target, string? uri, bool signs)
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = AdmittedApi(gate);

        Signed(c, uri).ShouldBe(signs ? $"Bearer {Secret}" : "refused", target);
    }

    [Theory]
    [InlineData("the Git host", "https://git.api.test/octo/repo/info/refs", true)]
    [InlineData("an API host", "https://api.example.test/user", false)]
    [InlineData("another host", "https://evil.example.test/octo/repo", false)]
    [InlineData("another provider's Git host", "https://git.other.test/octo/repo", false)]
    [InlineData("plain http", "http://git.api.test/octo/repo", false)]
    [InlineData("another port", "https://git.api.test:8443/octo/repo", false)]
    [InlineData("userinfo", "https://user@git.api.test/octo/repo", false)]
    [InlineData("no target", null, false)]
    public async Task sign_attaches_basic_only_to_the_git_host(string target, string? uri, bool signs)
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = gate.Register(Egress.EgressHarness.Person);
        c.Admit(EgressKind.Http, "git.api.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();
        c.Open().ShouldBe(EgressAnswer.Ok);

        Signed(c, uri).ShouldBe(signs ? $"Basic {Basic}" : "refused", target);
    }

    [Fact]
    public async Task sign_refuses_a_request_that_names_another_host_in_its_header()
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = AdmittedApi(gate);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{ApiHost}/user");
        request.Headers.Host = "evil.example.test";

        c.Sign(request).ShouldBeFalse();
        request.Headers.Authorization.ShouldBeNull();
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
    public async Task sign_refuses_a_host_the_provider_does_not_sign_for_whatever_an_option_says()
    {
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid(), [ApiHost, "evil.example.test", "api.other.test"]));
        using var c = AdmittedApi(gate);

        Signed(c, "https://evil.example.test/user").ShouldBe("refused");
        Signed(c, "https://api.other.test/user").ShouldBe("refused");
        Signed(c, $"https://{ApiHost}/user").ShouldBe($"Bearer {Secret}");
    }

    [Fact]
    public async Task a_connection_cut_while_its_own_window_still_leases_signs_nothing()
    {
        // The switch of another org cuts every connection of a workspace it has a window in, whichever windows they were registered with.
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var c = AdmittedApi(gate);
        var other = new OrgId(Guid.NewGuid());
        using var second = await gate.OpenAsync(Egress.EgressHarness.Person, other, Egress.EgressHarness.Private, CancellationToken.None);

        gate.CutOrg(other);

        c.Cut.IsCancellationRequested.ShouldBeTrue();
        Signed(c, $"https://{ApiHost}/user").ShouldBe("refused");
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

    [Theory]
    [InlineData("before registering", "NoCommand")]
    [InlineData("before admitting", "NoCommand")]
    [InlineData("before opening", "NoCommand")]
    [InlineData("before signing", null)]
    [InlineData("before recording", null)]
    public async Task a_hop_is_refused_at_every_step_once_its_parent_is_cut(string when, string? refused)
    {
        // The parent alone is cut: its own command still leases live, as it does in the moment before a cut reaches everything.
        var gate = ApiGate();
        using var window = await ApiWindow(gate, ApiLease(Guid.NewGuid()));
        using var parent = AdmittedApi(gate);
        void Cut() => parent.CutLocked = true;
        if (when == "before registering") Cut();
        using var hop = parent.RegisterHop();
        if (when == "before admitting") Cut();
        var verdict = hop.Admit(EgressKind.Http, ApiHost, 443, overRate: false, maxOpen: 64);
        if (when == "before opening") Cut();
        verdict ??= hop.Open() is { Refused: not null } no ? no : null;
        (verdict?.Refused.ToString()).ShouldBe(refused);
        if (refused is not null) return;

        if (when == "before signing") Cut();
        Signed(hop, $"https://{ApiHost}/user").ShouldBe(when == "before signing" ? "refused" : $"Bearer {Secret}");
        if (when == "before recording") Cut();
        hop.GitUsed(null, GitOperation.ApiRead);
        window.Record.GitUses.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("the connection removed", "before opening", "GitUnavailable")]
    [InlineData("the connection removed", "before signing", "")]
    [InlineData("the switch off", "before opening", "Off")]
    [InlineData("the switch off", "before signing", "")]
    [InlineData("the command ended", "before opening", "NoCommand")]
    [InlineData("the command ended", "before signing", "")]
    public async Task a_cut_between_admission_and_signing_signs_nothing_for_an_api_host(string cut, string when, string opens)
    {
        var gate = ApiGate();
        var id = Guid.NewGuid();
        var window = await ApiWindow(gate, ApiLease(id));
        using var c = gate.Register(Egress.EgressHarness.Person);
        c.Admit(EgressKind.Http, ApiHost, 443, overRate: false, maxOpen: 64).ShouldBeNull();
        if (when == "before signing") c.Open().ShouldBe(EgressAnswer.Ok);

        switch (cut)
        {
            case "the connection removed": gate.CutConnection(id); break;
            case "the switch off": gate.CutOrg(Egress.EgressHarness.Org); break;
            case "the command ended": window.Dispose(); break;
            default: throw new ArgumentOutOfRangeException(nameof(cut));
        }

        if (when == "before opening") c.Open().Refused.ToString().ShouldBe(opens);
        Signed(c, $"https://{ApiHost}/user").ShouldBe("refused");
        c.Cut.IsCancellationRequested.ShouldBeTrue();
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
    private static string Signed(EgressConnection c, string? uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri is null ? null : new Uri(uri, UriKind.RelativeOrAbsolute));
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
