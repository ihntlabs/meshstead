using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

public class WorkspaceNetworkAllowlistTests
{
    private static readonly IReadOnlySet<(string Host, int Port)> NoInternal =
        new HashSet<(string Host, int Port)>();

    [Theory]
    [InlineData("API.GitHub.COM", "api.github.com")]
    [InlineData("  pypi.org.  ", "pypi.org")]
    [InlineData("*.NPMJS.org", "*.npmjs.org")]
    [InlineData("*.sub-1.example.co.uk", "*.sub-1.example.co.uk")]
    public void valid_patterns_are_canonicalized(string raw, string expected)
    {
        WorkspaceNetworkAllowlist.TryNormalizePattern(raw, out var normalized, out var error).ShouldBeTrue(error);
        normalized.ShouldBe(expected);
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("*.com")]
    [InlineData("localhost")]
    [InlineData("https://github.com")]
    [InlineData("github.com/org/repo")]
    [InlineData("github.com:443")]
    [InlineData("user@github.com")]
    [InlineData("*.*.github.com")]
    [InlineData("foo*.github.com")]
    [InlineData("1.2.3.4")]
    [InlineData("-bad.example.com")]
    [InlineData("bad-.example.com")]
    [InlineData("bad host.com")]
    public void invalid_patterns_are_rejected(string raw)
    {
        WorkspaceNetworkAllowlist.TryNormalizePattern(raw, out var normalized, out var error).ShouldBeFalse();
        normalized.ShouldBeNull();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void wildcard_matches_subdomains_only_and_is_case_insensitive()
    {
        var patterns = WorkspaceNetworkAllowlist.EffectivePatterns([], ["*.Example.COM", "api.github.com"]);
        WorkspaceNetworkAllowlist.Allows("sub.example.com", patterns).ShouldBeTrue();
        WorkspaceNetworkAllowlist.Allows("DEEP.SUB.EXAMPLE.COM.", patterns).ShouldBeTrue();
        WorkspaceNetworkAllowlist.Allows("example.com", patterns).ShouldBeFalse();
        WorkspaceNetworkAllowlist.Allows("badexample.com", patterns).ShouldBeFalse();
        WorkspaceNetworkAllowlist.Allows("API.GITHUB.COM", patterns).ShouldBeTrue();
    }

    [Fact]
    public void curated_presets_expand_expected_hosts()
    {
        var patterns = WorkspaceNetworkAllowlist.EffectivePatterns(["packages", "github"], []);
        WorkspaceNetworkAllowlist.Allows("registry.npmjs.org", patterns).ShouldBeTrue();
        WorkspaceNetworkAllowlist.Allows("pypi.org", patterns).ShouldBeTrue();
        WorkspaceNetworkAllowlist.Allows("github.com", patterns).ShouldBeTrue();
        WorkspaceNetworkAllowlist.Allows("evil.test", patterns).ShouldBeFalse();
    }

    [Fact]
    public void normalize_hosts_enforces_max_cap_and_dedupes()
    {
        var entries = Enumerable.Range(0, WorkspaceNetworkAllowlist.MaxAllowedHosts)
            .Select(i => $"host-{i}.example.com")
            .Concat(["HOST-0.EXAMPLE.COM"])
            .ToArray();
        WorkspaceNetworkAllowlist.TryNormalizeHosts(entries, out var ok, out var err).ShouldBeTrue(err);
        ok!.Count.ShouldBe(WorkspaceNetworkAllowlist.MaxAllowedHosts);

        var tooMany = Enumerable.Range(0, WorkspaceNetworkAllowlist.MaxAllowedHosts + 1)
            .Select(i => $"host-{i}.example.com")
            .ToArray();
        WorkspaceNetworkAllowlist.TryNormalizeHosts(tooMany, out _, out var capErr).ShouldBeFalse();
        capErr.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void decide_enforces_allowlist_for_connect_and_brokered_http_while_preserving_internal_destinations()
    {
        var policy = EgressPolicy.Restricted(WorkspaceNetworkAllowlist.EffectivePatterns(["github"], ["custom.internal.test"]));

        var allowed = new EgressAsk("p-1", EgressKind.Connect, "api.github.com", 443, false, false, 0);
        EgressDecision.Decide(allowed, policy, 16, NoInternal).ShouldBeNull();

        var customAllowed = new EgressAsk("r-2", EgressKind.Connect, "custom.internal.test", 443, false, false, 0);
        EgressDecision.Decide(customAllowed, policy, 16, NoInternal).ShouldBeNull();

        var deniedConnect = new EgressAsk("p-1", EgressKind.Connect, "evil.example.org", 443, false, false, 0);
        EgressDecision.Decide(deniedConnect, policy, 16, NoInternal).ShouldBe(EgressAnswer.No(EgressRefusal.NotAllowed));

        var deniedHttp = new EgressAsk("p-1", EgressKind.Http, "evil.example.org", 80, false, false, 0);
        EgressDecision.Decide(deniedHttp, policy, 16, NoInternal).ShouldBe(EgressAnswer.No(EgressRefusal.NotAllowed));

        var listedInternal = new HashSet<(string Host, int Port)> { ("git.broker.internal", 8080) };
        var askInternal = new EgressAsk("p-1", EgressKind.Http, "git.broker.internal", 8080, false, false, 0);
        EgressDecision.Decide(askInternal, policy, 16, listedInternal).ShouldBeNull();
    }

    [Fact]
    public void empty_allowlist_denies_all_external_hosts()
    {
        var empty = EgressPolicy.Restricted(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        empty.IsRestricted.ShouldBeTrue();
        var ask = new EgressAsk("p-1", EgressKind.Connect, "pypi.org", 443, false, false, 0);
        EgressDecision.Decide(ask, empty, 16, NoInternal).ShouldBe(EgressAnswer.No(EgressRefusal.NotAllowed));
    }

    [Fact]
    public void intersect_requires_all_active_allowlists_and_off_wins()
    {
        var full = new EgressPolicy(true);
        var githubOnly = EgressPolicy.Restricted(WorkspaceNetworkAllowlist.EffectivePatterns(["github"], []));
        var customOnly = EgressPolicy.Restricted(WorkspaceNetworkAllowlist.EffectivePatterns([], ["api.github.com", "pypi.org"]));

        var a = EgressPolicy.Intersect(full, githubOnly);
        a.IsRestricted.ShouldBeTrue();
        a.AllowsHost("github.com").ShouldBeTrue();
        a.AllowsHost("pypi.org").ShouldBeFalse();

        var b = EgressPolicy.Intersect(githubOnly, customOnly);
        b.AllowsHost("api.github.com").ShouldBeTrue();
        b.AllowsHost("github.com").ShouldBeFalse();
        b.AllowsHost("pypi.org").ShouldBeFalse();

        EgressPolicy.Intersect(githubOnly, EgressPolicy.Off).ShouldBe(EgressPolicy.Off);
    }
}
