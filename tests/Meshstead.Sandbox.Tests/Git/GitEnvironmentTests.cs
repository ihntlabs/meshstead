using System.Text.Json;
using Meshstead.Sandbox.Git;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Git;

/// <summary>
/// The fixed per-command Git environment (<see cref="GitEnvironment"/>): the request's non-secret transport descriptors become the
/// spec's exact <c>GIT_CONFIG_*</c> entries plus <c>GIT_TERMINAL_PROMPT=0</c>, nothing else, and nothing of any of it is caller-shaped
/// beyond the canonical kind and host. Provider-neutral: the sandbox knows no provider name, so a descriptor's kind is carried
/// through validation only, never into the environment.
/// </summary>
public sealed class GitEnvironmentTests
{
    private static readonly GitTransport GitHub = new("github", "github.com");
    private static readonly GitTransport Example = new("example", "git.example.com");

    [Fact]
    public void no_transports_is_no_environment()
    {
        GitEnvironment.For(null).ShouldBeNull();
        GitEnvironment.For([]).ShouldBeNull();
    }

    [Fact]
    public void one_transport_is_the_specs_exact_environment()
    {
        GitEnvironment.For([GitHub]).ShouldBe(
        [
            "GIT_CONFIG_COUNT=1",
            "GIT_CONFIG_KEY_0=url.http://github.com:443/.insteadOf",
            "GIT_CONFIG_VALUE_0=https://github.com/",
            "GIT_TERMINAL_PROMPT=0",
        ]);
    }

    [Fact]
    public void two_transports_number_the_pairs_under_one_count_in_the_descriptors_order()
    {
        GitEnvironment.For([GitHub, Example]).ShouldBe(
        [
            "GIT_CONFIG_COUNT=2",
            "GIT_CONFIG_KEY_0=url.http://github.com:443/.insteadOf",
            "GIT_CONFIG_VALUE_0=https://github.com/",
            "GIT_CONFIG_KEY_1=url.http://git.example.com:443/.insteadOf",
            "GIT_CONFIG_VALUE_1=https://git.example.com/",
            "GIT_TERMINAL_PROMPT=0",
        ]);

        // The descriptors' order is the environment's order.
        GitEnvironment.For([Example, GitHub])![^5].ShouldBe("GIT_CONFIG_KEY_0=url.http://git.example.com:443/.insteadOf");
    }

    [Theory]
    // Kinds: the shape registered connection-kind ids have, nothing else. The kind is never emitted into the environment,
        // so its grammar is a sanity bound, not a security boundary.
    [InlineData("")]                       // empty
    [InlineData("-lead")]                  // a hyphen first
    [InlineData("Upper")]                  // upper case
    [InlineData("has space")]              // a space
    [InlineData("has/slash")]              // a slash
    [InlineData("has:colon")]              // a colon
    [InlineData("bad!")]                   // punctuation
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]   // 33 characters
    public void a_kind_outside_the_kind_id_shape_is_refused(string kind)
    {
        Should.Throw<ArgumentException>(() => GitEnvironment.For([new GitTransport(kind, "github.com")]));
    }

    // The one parity matrix, literal for literal the same in Meshstead.Core.Tests' GitProviderCatalogTests: the sandbox
    // and the catalog read a Git host with ONE grammar (<see cref="GitHost.IsCanonical"/>), so every row below must
    // carry the same input and the same expected answer on both sides of the wire. The host is interpolated into
    // fixed environment text, so anything the rule refuses is refused here rather than trusted there.
    public static readonly TheoryData<string> HostsThatAreNotCanonical = new()
    {
        "GitHub.com",                   // upper case
        "github.com.",                  // a trailing dot
        "github..com",                  // an empty label
        "github.com:443",               // a port
        "",                             // an empty host
        "github .com",                  // a space
        "github.com/evil",              // a path
        "user@github.com",              // user-info
        "-git.example",                 // a leading hyphen in a part
        "git-.example",                 // a trailing hyphen in a part
        "-",                            // a lone hyphen
        "example.123",                  // a numeric final label
        "git_hub.example.com",          // an underscore in a part
        "1.2.3.4",                      // an IPv4 address
        "[::1]",                        // an IPv6 address
        "::1",                          // an IPv6 address, bare
    };

    [Theory]
    [MemberData(nameof(HostsThatAreNotCanonical))]
    public void a_host_that_is_not_a_canonical_name_is_refused(string host)
    {
        Should.Throw<ArgumentException>(() => GitEnvironment.For([new GitTransport("github", host)]));
    }

    // The accepted half of the same parity matrix, identical in GitProviderCatalogTests.
    public static readonly TheoryData<string> HostsThatAreCanonical = new()
    {
        "github.com",
        "git.example-site.org",
        "git.a1.example.org",
        "gitserver",
        "a",
        "xn--bcher-kva.example.org",
    };

    [Theory]
    [MemberData(nameof(HostsThatAreCanonical))]
    public void a_canonical_name_of_any_depth_is_accepted(string host)
    {
        GitEnvironment.For([new GitTransport("git", host)])!.ShouldContain($"GIT_CONFIG_VALUE_0=https://{host}/");
    }

    [Theory]
    // A descriptor whose member is JSON null is the refusal's own case, not a crash: the fixed sentence, never a 500.
    // The same two rows are pinned at the API wire in SandboxApiTests.
    [InlineData("kind")]
    [InlineData("host")]
    public void a_null_member_is_the_fixed_refusal_not_a_crash(string member)
    {
        var transport = member == "kind" ? new GitTransport(null!, "github.com") : new GitTransport("github", null!);
        var ex = Should.Throw<ArgumentException>(() => GitEnvironment.For([transport]));
        ex.Message.ShouldBe(member == "kind"
            ? "A Git transport's kind is not a kind id."
            : "A Git transport's host is not a canonical host.");
    }

    [Fact]
    public void the_same_kind_twice_is_refused_whatever_its_hosts()
    {
        Should.Throw<ArgumentException>(() => GitEnvironment.For([GitHub, new GitTransport("github", "git.example.com")]));
    }

    [Fact]
    public void the_same_host_twice_is_refused_whatever_its_kinds()
    {
        Should.Throw<ArgumentException>(() => GitEnvironment.For([GitHub, new GitTransport("other", "github.com")]));
    }

    [Fact]
    public void the_same_pair_twice_is_refused()
    {
        Should.Throw<ArgumentException>(() => GitEnvironment.For([GitHub, GitHub]));
    }

    [Fact]
    public void eight_transports_are_the_most()
    {
        var eight = Enumerable.Range(0, 8).Select(i => new GitTransport($"k{i}", $"git{i}.example.com")).ToArray();
        GitEnvironment.For(eight)![0].ShouldBe("GIT_CONFIG_COUNT=8");

        var nine = Enumerable.Range(0, 9).Select(i => new GitTransport($"k{i}", $"git{i}.example.com")).ToArray();
        Should.Throw<ArgumentException>(() => GitEnvironment.For(nine));
    }

    [Fact]
    public void a_null_descriptor_is_refused()
    {
        Should.Throw<ArgumentException>(() => GitEnvironment.For([null!]));
    }

    // ---- signed hosts and a commit identity (protocol 7) -----------------------------------------------------

    private static readonly string[] GitHubPairs =
    [
        "GIT_CONFIG_COUNT=1",
        "GIT_CONFIG_KEY_0=url.http://github.com:443/.insteadOf",
        "GIT_CONFIG_VALUE_0=https://github.com/",
        "GIT_TERMINAL_PROMPT=0",
    ];

    [Fact]
    public void a_descriptors_signed_hosts_are_one_variable_more_and_nothing_else()
    {
        GitEnvironment.SignedHostsVariable.ShouldBe("MESHSTEAD_SIGNED_HOSTS");
        GitEnvironment.For([GitHub with { SignedHosts = ["api.example.com", "uploads.example.com"] }]).ShouldBe(
            [.. GitHubPairs, "MESHSTEAD_SIGNED_HOSTS=api.example.com,uploads.example.com"]);
    }

    [Fact]
    public void several_descriptors_signed_hosts_join_in_the_descriptors_order()
    {
        GitEnvironment.For([GitHub with { SignedHosts = ["z.example.com"] }, Example, new GitTransport("third", "third.example.com", ["a.example.com"])])![^1]
            .ShouldBe("MESHSTEAD_SIGNED_HOSTS=z.example.com,a.example.com");
    }

    [Fact]
    public void no_signed_hosts_is_no_variable()
    {
        GitEnvironment.For([GitHub]).ShouldBe(GitHubPairs);
        GitEnvironment.For([GitHub with { SignedHosts = [] }]).ShouldBe(GitHubPairs);
    }

    [Fact]
    public void a_commit_identity_is_two_more_config_pairs_under_the_one_count()
    {
        GitEnvironment.For([GitHub with { CommitName = "octocat", CommitEmail = "1+octocat@users.example.com" }, Example]).ShouldBe(
        [
            "GIT_CONFIG_COUNT=4",
            "GIT_CONFIG_KEY_0=url.http://github.com:443/.insteadOf",
            "GIT_CONFIG_VALUE_0=https://github.com/",
            "GIT_CONFIG_KEY_1=url.http://git.example.com:443/.insteadOf",
            "GIT_CONFIG_VALUE_1=https://git.example.com/",
            "GIT_CONFIG_KEY_2=user.name",
            "GIT_CONFIG_VALUE_2=octocat",
            "GIT_CONFIG_KEY_3=user.email",
            "GIT_CONFIG_VALUE_3=1+octocat@users.example.com",
            "GIT_TERMINAL_PROMPT=0",
        ]);
    }

    [Fact]
    public void the_identity_is_the_first_descriptors_that_has_one()
    {
        var env = GitEnvironment.For(
        [
            Example,
            GitHub with { CommitName = "first", CommitEmail = "first@example.com" },
            new GitTransport("third", "third.example.com", CommitName: "second", CommitEmail: "second@example.com"),
        ])!;
        env[0].ShouldBe("GIT_CONFIG_COUNT=5");
        env.ShouldContain("GIT_CONFIG_VALUE_3=first");
        env.ShouldContain("GIT_CONFIG_VALUE_4=first@example.com");
        env.ShouldNotContain(e => e.Contains("second", StringComparison.Ordinal));
    }

    public static readonly TheoryData<string, string?[]> SignedHostsThatAreRefused = new()
    {
        { "bad", ["API.example.com"] },
        { "a comma, which would read as two", ["api.example.com,evil.example.com"] },
        { "an address", ["127.0.0.1"] },
        { "a port", ["api.example.com:443"] },
        { "null", ["api.example.com", null] },
        { "repeated in one descriptor", ["api.example.com", "api.example.com"] },
        { "a ninth", ["a1.example.com", "a2.example.com", "a3.example.com", "a4.example.com", "a5.example.com", "a6.example.com", "a7.example.com", "a8.example.com", "a9.example.com"] },
        { "the descriptor's own Git host", ["github.com"] },
    };

    [Theory]
    [MemberData(nameof(SignedHostsThatAreRefused))]
    public void a_signed_host_that_is_not_one_is_refused(string situation, string?[] hosts)
    {
        var ex = Should.Throw<ArgumentException>(() => GitEnvironment.For([GitHub with { SignedHosts = hosts! }]), situation);
        ex.Message.ShouldBe("A Git transport's signed host is not a canonical host.", situation);
    }

    [Theory]
    [InlineData("repeated across descriptors", "api.example.com")]
    [InlineData("an earlier descriptor's Git host", "git.example.com")]
    [InlineData("a later descriptor's Git host", "late.example.com")]
    public void a_signed_host_another_descriptor_names_is_refused(string situation, string host)
    {
        var ex = Should.Throw<ArgumentException>(() => GitEnvironment.For(
            [Example with { SignedHosts = ["api.example.com"] }, GitHub with { SignedHosts = [host] }, new GitTransport("late", "late.example.com")]), situation);
        ex.Message.ShouldBe("A Git transport's signed host is not a canonical host.", situation);
    }

    [Fact]
    public void eight_signed_hosts_are_the_most_of_one_descriptor()
    {
        GitEnvironment.MaxSignedHosts.ShouldBe(8);
        var eight = Enumerable.Range(0, 8).Select(i => $"a{i}.example.com").ToArray();
        GitEnvironment.For([GitHub with { SignedHosts = eight }])![^1].ShouldBe("MESHSTEAD_SIGNED_HOSTS=" + string.Join(",", eight));
    }

    [Theory]
    [InlineData("a name alone", "octocat", null)]
    [InlineData("an email alone", null, "a@example.com")]
    [InlineData("a name with a line break", "octo\ncat", "a@example.com")]
    [InlineData("a name with a bracket", "octo<cat", "a@example.com")]
    [InlineData("an empty name", "", "a@example.com")]
    [InlineData("an email with a space", "octocat", "a b@example.com")]
    [InlineData("an email with no at-sign", "octocat", "example.com")]
    public void a_commit_identity_that_is_not_one_is_refused_wherever_it_stands(string situation, string? name, string? email)
    {
        var bad = GitHub with { CommitName = name, CommitEmail = email };
        foreach (var transports in new GitTransport[][] { [bad], [Example with { CommitName = "ok", CommitEmail = "ok@example.com" }, bad] })
        {
            var ex = Should.Throw<ArgumentException>(() => GitEnvironment.For(transports), situation);
            ex.Message.ShouldBe("A Git transport's commit identity is not usable.", situation);
        }
    }

    [Fact]
    public void the_new_members_ride_the_wire_only_when_they_are_set()
    {
        JsonSerializer.Serialize(GitHub, Json).ShouldBe("""{"kind":"github","host":"github.com"}""");
        JsonSerializer.Serialize(GitHub with { SignedHosts = ["api.example.com"], CommitName = "o", CommitEmail = "o@x" }, Json)
            .ShouldBe("""{"kind":"github","host":"github.com","signedHosts":["api.example.com"],"commitName":"o","commitEmail":"o@x"}""");
        var read = JsonSerializer.Deserialize<GitTransport>("""{"kind":"github","host":"github.com","signedHosts":["api.example.com"],"commitName":"o","commitEmail":"o@x"}""", Json)!;
        read.SignedHosts.ShouldBe(["api.example.com"]);
        (read.CommitName, read.CommitEmail).ShouldBe(("o", "o@x"));
    }

    [Fact]
    public void a_descriptors_printed_form_holds_no_commit_identity()
    {
        (GitHub with { SignedHosts = ["api.example.com"], CommitName = "octocat", CommitEmail = "o@x" }).ToString()
            .ShouldBe("GitTransport { Kind = github, Host = github.com }");
    }

    // ---- the wire: the additive field reads as null from old and new JSON alike -----------------------------

    [Fact]
    public void old_json_without_the_field_reads_as_no_transports()
    {
        var request = JsonSerializer.Deserialize<RunRequest>("""{"command":"git status","timeoutSeconds":30}""", Json);
        request.ShouldNotBeNull();
        request.GitTransports.ShouldBeNull();

        // The other way: the field rides the wire as null when there are no descriptors (as every optional field here does),
        // which a sandbox from before it reads as absent.
        JsonSerializer.Serialize(new RunRequest("git status", null, 30), Json).ShouldContain("\"gitTransports\":null");
        JsonSerializer.Serialize(new RunRequest("git status", null, 30, GitTransports: [GitHub]), Json)
            .ShouldContain(""""gitTransports":[{"kind":"github","host":"github.com"}]"""");
    }

    [Fact]
    public void run_spec_carries_the_environment_apart_from_the_machine_profile()
    {
        // Additive, and only ever the fixed entries: RunSpec's other callers pass nothing, so a command without descriptors
        // reaches a backend with no extra environment at all.
        new RunSpec("r-0123456789abcdef0123456789abcdef", ["true"], null, TimeSpan.FromSeconds(10), 1000, null).ExtraEnvironment.ShouldBeNull();
        var env = GitEnvironment.For([GitHub]);
        new RunSpec("r-0123456789abcdef0123456789abcdef", ["true"], null, TimeSpan.FromSeconds(10), 1000, null, ExtraEnvironment: env).ExtraEnvironment.ShouldBe(env);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}
