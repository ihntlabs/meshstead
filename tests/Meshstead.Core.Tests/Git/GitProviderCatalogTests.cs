using Meshstead.Connections;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The Git broker's provider catalog (credential-brokered Git, Task 1): every registered connection kind that is a Git provider,
/// validated once - canonical host, exact <c>https://{host}/</c> prefix, unique kind id and host - and found by id or host. The
/// catalog is provider-neutral: a Git kind needs no display name, and a kind that is not a Git provider is not listed.
/// </summary>
public sealed class GitProviderCatalogTests
{
    [Fact]
    public void a_git_kind_is_found_by_its_id_and_only_its_id()
    {
        // Given a catalog holding one provider
        var catalog = new GitProviderCatalog([new GitKind("github", "github.com")]);

        // Then its id finds it, and nothing else does
        catalog.ForKind("github").ShouldBeOfType<GitKind>();
        catalog.ForKind("github")!.Id.ShouldBe("github");
        catalog.ForKind("GitHub").ShouldBeNull();
        catalog.ForKind("gitlab").ShouldBeNull();
        catalog.All.ShouldHaveSingleItem();
    }

    [Fact]
    public void a_git_kind_is_found_by_its_host_and_only_its_host()
    {
        // Given a catalog holding one provider
        var catalog = new GitProviderCatalog([new GitKind("github", "github.com")]);

        // Then its Git host finds it, and another host - even the provider's own API host - does not
        catalog.ForHost("github.com").ShouldBeOfType<GitKind>();
        catalog.ForHost("api.github.com").ShouldBeNull();
        catalog.ForHost("github.com.").ShouldBeNull();
        catalog.ForHost("GITHUB.COM").ShouldBeNull();
    }

    [Fact]
    public void kinds_that_are_not_git_providers_are_not_listed()
    {
        // Given kinds of which only one is a Git provider
        var catalog = new GitProviderCatalog([new GitKind("github", "github.com"), new PlainKind("home_assistant")]);

        // Then only the provider is in the catalog, and the others are not
        catalog.All.ShouldHaveSingleItem();
        catalog.All[0].Id.ShouldBe("github");
        catalog.ForKind("home_assistant").ShouldBeNull();
        catalog.ForHost("").ShouldBeNull();
    }

    public static readonly TheoryData<string, string> PrefixesThatAreNotTheCanonicalOne = new()
    {
        // The control that the row is red on the prefix: the default in GitKind is exactly https://{host}/.
        { "plain http", "http://github.com/" },
        { "no trailing slash", "https://github.com" },
        { "a port", "https://github.com:443/" },
        { "another host of the provider's own", "https://api.github.com/" },
        { "a host that only starts the same", "https://github.com.evil.example/" },
    };

    [Theory]
    [MemberData(nameof(PrefixesThatAreNotTheCanonicalOne))]
    public void a_prefix_that_is_not_exactly_https_host_slash_is_refused(string situation, string prefix)
    {
        // Given a Git kind whose remote prefix is not exactly https://{GitHost}/
        var kind = new GitKind("github", "github.com", prefix);

        // When the catalog is made
        var making = () => new GitProviderCatalog([kind]);

        // Then it refuses, naming the kind and the exact prefix the host requires
        var stop = Should.Throw<InvalidOperationException>(making, situation);
        stop.Message.ShouldContain(nameof(GitKind));
        stop.Message.ShouldContain("https://github.com/");
    }

    // The one parity matrix, literal for literal the same in Meshstead.Sandbox.Tests' GitEnvironmentTests: the catalog
    // and the sandbox read a Git host with ONE grammar (GitHost.IsCanonical in Meshstead.SandboxProtocol), so every row
    // below must carry the same input and the same expected answer on both sides of the wire. Before the rule was
    // shared, the Origin-backed catalog accepted the underscore and IPv4 rows the sandbox refused.
    public static readonly TheoryData<string, string> HostsThatAreNotCanonical = new()
    {
        { "upper case", "GitHub.com" },
        { "a trailing dot", "github.com." },
        { "an empty label", "github..com" },
        { "a port", "github.com:443" },
        { "an empty host", "" },
        { "a space", "github .com" },
        { "a path", "github.com/evil" },
        { "user-info", "user@github.com" },
        { "a leading hyphen in a part", "-git.example" },
        { "a trailing hyphen in a part", "git-.example" },
        { "a lone hyphen", "-" },
        { "a numeric final label", "example.123" },
        { "an underscore in a part", "git_hub.example.com" },
        { "an IPv4 address", "1.2.3.4" },
        { "an IPv6 address", "[::1]" },
        { "an IPv6 address, bare", "::1" },
    };

    [Theory]
    [MemberData(nameof(HostsThatAreNotCanonical))]
    public void a_host_that_is_not_canonical_is_refused(string situation, string host)
    {
        // Given a Git kind whose Git host is not one spelling of one name
        var kind = new GitKind("github", host);

        // When the catalog is made
        var making = () => new GitProviderCatalog([kind]);

        // Then it refuses, naming the kind and its bad host
        var stop = Should.Throw<InvalidOperationException>(making, situation);
        stop.Message.ShouldContain(nameof(GitKind));
        stop.Message.ShouldContain("canonical", Case.Insensitive);
    }

    // The accepted half of the same parity matrix, identical in GitEnvironmentTests.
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
    public void a_canonical_git_host_is_accepted(string host)
    {
        var catalog = new GitProviderCatalog([new GitKind("git", host)]);
        catalog.ForHost(host).ShouldBeOfType<GitKind>();
        catalog.All.ShouldHaveSingleItem();
    }

    [Fact]
    public void two_git_kinds_with_one_id_are_refused()
    {
        // Given two Git providers that took one kind id
        var kinds = new IConnectionKind[] { new GitKind("github", "github.com"), new GitKind("github", "git.example.com") };

        // When the catalog is made
        var making = () => new GitProviderCatalog(kinds);

        // Then it refuses, naming the id and both kinds that took it
        var stop = Should.Throw<InvalidOperationException>(making);
        stop.Message.ShouldContain("\"github\"");
        stop.Message.ShouldContain("GitKind");
    }

    [Fact]
    public void two_git_kinds_with_one_host_are_refused()
    {
        // Given two Git providers for one host
        var kinds = new IConnectionKind[] { new GitKind("github", "github.com"), new GitKind("impostor", "github.com") };

        // When the catalog is made
        var making = () => new GitProviderCatalog(kinds);

        // Then it refuses, naming the host and both kinds that took it
        var stop = Should.Throw<InvalidOperationException>(making);
        stop.Message.ShouldContain("\"github.com\"");
        stop.Message.ShouldContain("GitKind");
    }

    [Fact]
    public void an_api_host_finds_its_kind()
    {
        // Given two providers, of which one signs for API hosts
        var github = new GitKind("github", "github.com", apiHosts: ["api.github.com", "uploads.github.com"]);
        var catalog = new GitProviderCatalog([github, new GitKind("gitlab", "gitlab.com")]);

        // Then each API host finds its kind, by its one spelling, and a Git host is never one
        catalog.ForApiHost("api.github.com").ShouldBeSameAs(github);
        catalog.ForApiHost("uploads.github.com").ShouldBeSameAs(github);
        catalog.ForApiHost("API.github.com").ShouldBeNull();
        catalog.ForApiHost("api.github.com.").ShouldBeNull();
        catalog.ForApiHost("github.com").ShouldBeNull();
        catalog.ForApiHost("gitlab.com").ShouldBeNull();
        catalog.ForApiHost("").ShouldBeNull();
        catalog.ForHost("api.github.com").ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(HostsThatAreNotCanonical))]
    public void an_api_host_must_be_canonical(string situation, string host)
    {
        // Given a Git kind with an API host that is not one spelling of one name, and is among its hosts
        var kind = new GitKind("github", "github.com", apiHosts: [host]);

        // When the catalog is made
        var making = () => new GitProviderCatalog([kind]);

        // Then it refuses, naming the kind and why
        var stop = Should.Throw<InvalidOperationException>(making, situation);
        stop.Message.ShouldContain(nameof(GitKind));
        stop.Message.ShouldContain("canonical", Case.Insensitive);
    }

    [Fact]
    public void an_api_host_must_be_among_the_kinds_hosts()
    {
        // Given a Git kind that signs for a host its secret is not recorded for
        var kind = new GitKind("github", "github.com", apiHosts: ["api.github.com"], hosts: ["github.com"]);

        // When the catalog is made
        var making = () => new GitProviderCatalog([kind]);

        // Then it refuses, naming the kind and the host
        var stop = Should.Throw<InvalidOperationException>(making);
        stop.Message.ShouldContain(nameof(GitKind));
        stop.Message.ShouldContain("\"api.github.com\"");
    }

    [Theory]
    [InlineData("its own Git host", true)]
    [InlineData("another kind's Git host", false)]
    public void an_api_host_is_never_a_git_host(string situation, bool own)
    {
        // Given a Git kind whose API host is also a Git host
        var kinds = own
            ? new IConnectionKind[] { new GitKind("github", "github.com", apiHosts: ["github.com"]) }
            : [new GitKind("github", "github.com", apiHosts: ["git.example.com"]), new GitKind("other", "git.example.com")];

        // When the catalog is made
        var making = () => new GitProviderCatalog(kinds);

        // Then it refuses, naming the kind and the host
        var stop = Should.Throw<InvalidOperationException>(making, situation);
        stop.Message.ShouldContain(nameof(GitKind));
        stop.Message.ShouldContain(own ? "\"github.com\"" : "\"git.example.com\"");
    }

    [Fact]
    public void two_kinds_cannot_share_an_api_host()
    {
        // Given two Git providers that sign for one API host
        var kinds = new IConnectionKind[]
        {
            new GitKind("github", "github.com", apiHosts: ["api.example.com"]),
            new GitKind("other", "git.example.com", apiHosts: ["api.example.com"]),
        };

        // When the catalog is made
        var making = () => new GitProviderCatalog(kinds);

        // Then it refuses, naming the host and the kinds
        var stop = Should.Throw<InvalidOperationException>(making);
        stop.Message.ShouldContain("\"api.example.com\"");
        stop.Message.ShouldContain(nameof(GitKind));
    }

    [Fact]
    public void a_kind_that_signs_for_no_api_host_is_a_provider_as_before()
    {
        // Given a Git kind that says nothing of API hosts
        IGitConnectionKind kind = new MinimalGitKind();

        // Then it signs for none, and the catalog takes it
        kind.ApiHosts.ShouldBeEmpty();
        new GitProviderCatalog([kind]).ForHost("git.example.com").ShouldBeSameAs(kind);
    }

    [Fact]
    public void a_git_kind_needs_no_display_name()
    {
        // Given a Git provider whose display name is empty, as a minimal plugin might leave it
        var catalog = new GitProviderCatalog([new GitKind("github", "github.com", name: "")]);

        // Then the catalog takes it anyway: the broker resolves by kind and host, never by name
        catalog.ForKind("github").ShouldBeOfType<GitKind>();
        catalog.ForHost("github.com").ShouldBeOfType<GitKind>();
    }

    /// <summary>A Git provider with every knob but the one under test at its canonical value. The display name is empty unless named.</summary>
    private sealed class GitKind(string id, string host, string? prefix = null, string name = "", string[]? apiHosts = null, string[]? hosts = null) : IGitConnectionKind
    {
        public string Id => id;
        public string DisplayName => name;
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => hosts ?? [host, .. apiHosts ?? []];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => host;
        public string HttpsRemotePrefix => prefix ?? $"https://{host}/";
        public IReadOnlyList<string> ApiHosts => apiHosts ?? [];
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A Git provider written before API hosts were: it declares none.</summary>
    private sealed class MinimalGitKind : IGitConnectionKind
    {
        public string Id => "minimal";
        public string DisplayName => "";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => ["git.example.com"];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => "git.example.com";
        public string HttpsRemotePrefix => "https://git.example.com/";
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A connection kind that is not a Git provider.</summary>
    private sealed class PlainKind(string id) : IConnectionKind
    {
        public string Id => id;
        public string DisplayName => "plain";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => ["example.com"];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }
}
