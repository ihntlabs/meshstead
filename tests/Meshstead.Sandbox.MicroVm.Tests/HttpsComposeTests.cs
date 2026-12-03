using System.Text.RegularExpressions;
using Meshstead.TestSupport;
using YamlDotNet.RepresentationModel;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// <c>deploy/compose.https.yaml</c> and <c>deploy/Caddyfile</c>: Caddy in front of the core, on a network of its own at a fixed address
/// (the core's known proxy), publishing 80 and 443. With it, the core's 8780 is published on 127.0.0.1 alone (setup --domain writes
/// MESHSTEAD_CORE_PUBLISH); without that value it is published as before, for a proxy that is already there (a Traefik on another host).
/// </summary>
public sealed partial class HttpsComposeTests
{
    private static readonly string Deploy = Path.Combine(KvmFixture.RepoRoot(), "deploy");
    private readonly string _text = File.ReadAllText(Path.Combine(Deploy, "compose.https.yaml"));
    private readonly YamlMappingNode _services;
    private readonly YamlMappingNode _root;

    public HttpsComposeTests()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(_text));
        _root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        _services = (YamlMappingNode)_root.Children["services"];
    }

    [Fact]
    public void the_https_file_publishes_80_and_443_from_caddy_and_core_only_on_localhost()
    {
        _services.Children.Keys.Select(k => ((YamlScalarNode)k).Value).ShouldBe(["caddy", "core"], ignoreOrder: true);
        var caddy = (YamlMappingNode)_services.Children["caddy"];
        ((YamlSequenceNode)caddy.Children["ports"]).Children.Select(p => ((YamlScalarNode)p).Value).ShouldBe(["80:80", "443:443"]);
        // The core's port is the default file's, narrowed by a value (MESHSTEAD_CORE_PUBLISH), not by !reset, which Podman's Compose lacks.
        ((YamlMappingNode)_services.Children["core"]).Children.ContainsKey("ports").ShouldBeFalse();
        _text.ShouldNotContain("!reset");

        Assert.SkipUnless(ComposeConfig.Available, "docker compose is not installed.");
        CorePort(ComposeConfig.StubEnv + "\nMESHSTEAD_CORE_PUBLISH=127.0.0.1:8780").ShouldBe("127.0.0.1:8780:8080");
        CorePort(ComposeConfig.StubEnv).ShouldBe("*:8780:8080", "without the value the core is published as before");
    }

    /// <summary>The core's one published port, rendered with compose.https.yaml, as host address (* for every interface), port and target.</summary>
    private static string CorePort(string env)
    {
        var port = ComposeConfig.Render(Deploy, ["compose.yaml", "compose.https.yaml"], env)
            .GetProperty("services").GetProperty("core").GetProperty("ports").EnumerateArray().ShouldHaveSingleItem();
        var host = port.TryGetProperty("host_ip", out var ip) ? ip.GetString() : "*";
        return $"{host}:{port.GetProperty("published").GetString()}:{port.GetProperty("target").GetInt32()}";
    }

    [Fact]
    public void caddy_is_pinned_by_digest_and_reaches_the_core_at_its_fixed_address()
    {
        var caddy = (YamlMappingNode)_services.Children["caddy"];
        Digest().IsMatch(((YamlScalarNode)caddy.Children["image"]).Value!).ShouldBeTrue("caddy is not pinned by digest");

        var https = (YamlMappingNode)((YamlMappingNode)_root.Children["networks"]).Children["https"];
        var subnet = (YamlScalarNode)((YamlMappingNode)((YamlSequenceNode)((YamlMappingNode)https.Children["ipam"]).Children["config"]).Children[0]).Children["subnet"];
        subnet.Value.ShouldBe("${MESHSTEAD_HTTPS_SUBNET:-172.30.80.0/29}");
        var address = (YamlScalarNode)((YamlMappingNode)((YamlMappingNode)caddy.Children["networks"]).Children["https"]).Children["ipv4_address"];
        address.Value.ShouldBe("${MESHSTEAD_HTTPS_PROXY_IP:-172.30.80.2}");

        var caddyfile = File.ReadAllText(Path.Combine(Deploy, "Caddyfile"));
        caddyfile.ShouldContain("{$MESHSTEAD_DOMAIN}");
        caddyfile.ShouldContain("reverse_proxy core:8080");
        // HTTP/3 off: UDP 443 is never published, so a host's VPN on it cannot stop Caddy starting.
        caddyfile.ShouldContain("protocols h1 h2");

        var previewCaddyfile = File.ReadAllText(Path.Combine(Deploy, "Caddyfile.preview"));
        previewCaddyfile.ShouldContain("{$MESHSTEAD_DOMAIN}");
        previewCaddyfile.ShouldContain("{$MESHSTEAD_PREVIEW_DOMAIN}");
        previewCaddyfile.ShouldContain("reverse_proxy core:8080");
        previewCaddyfile.ShouldContain("protocols h1 h2");

        var source = (YamlScalarNode)((YamlSequenceNode)caddy.Children["volumes"]).Children
            .OfType<YamlMappingNode>()
            .Single(m => m.Children.ContainsKey("source"))
            .Children["source"];
        source.Value.ShouldBe("${MESHSTEAD_CADDYFILE:-./Caddyfile}");

        var env = (YamlMappingNode)caddy.Children["environment"];
        ((YamlScalarNode)env.Children["MESHSTEAD_PREVIEW_DOMAIN"]).Value.ShouldBe("${MESHSTEAD_PREVIEW_DOMAIN:-}");
    }

    [Fact]
    public void merged_onto_the_default_only_core_joins_the_https_network_and_publishes_8780()
    {
        Assert.SkipUnless(ComposeConfig.Available, "docker compose is not installed.");
        var services = ComposeConfig.Render(Deploy, ["compose.yaml", "compose.https.yaml"]).GetProperty("services");
        services.GetProperty("core").GetProperty("ports").EnumerateArray()
            .Select(p => $"{p.GetProperty("published").GetString()}:{p.GetProperty("target").GetInt32()}").ShouldBe(["8780:8080"]);
        foreach (var service in services.EnumerateObject())
            service.Value.GetProperty("networks").EnumerateObject().Select(n => n.Name).Contains("https")
                .ShouldBe(service.Name is "core" or "caddy", service.Name);
        services.GetProperty("caddy").GetProperty("networks").GetProperty("https").GetProperty("ipv4_address").GetString().ShouldBe("172.30.80.2");
    }

    /// <summary>
    /// The core and Caddy both have fixed addresses on the https network, different ones, inside its subnet. With only Caddy's fixed, Docker
    /// gives the core (created first: Caddy depends on it) the subnet's first address, which is Caddy's, and Caddy never starts.
    /// </summary>
    [Fact]
    public void core_and_caddy_have_distinct_fixed_addresses_in_the_https_subnet()
    {
        Assert.SkipUnless(ComposeConfig.Available, "docker compose is not installed.");
        var services = ComposeConfig.Render(Deploy, ["compose.yaml", "compose.https.yaml"]).GetProperty("services");
        string? Address(string service)
        {
            var https = services.GetProperty(service).GetProperty("networks").GetProperty("https");
            return https.ValueKind == System.Text.Json.JsonValueKind.Object && https.TryGetProperty("ipv4_address", out var a) ? a.GetString() : null;
        }

        var core = Address("core");
        var caddy = Address("caddy");

        core.ShouldNotBeNull("the core has no fixed address on the https network");
        caddy.ShouldNotBeNull();
        core.ShouldNotBe(caddy);
        var subnet = System.Net.IPNetwork.Parse("172.30.80.0/29");
        subnet.Contains(System.Net.IPAddress.Parse(core)).ShouldBeTrue(core);
        subnet.Contains(System.Net.IPAddress.Parse(caddy)).ShouldBeTrue(caddy);
    }

    [GeneratedRegex(@"@sha256:[0-9a-f]{64}\b")]
    private static partial Regex Digest();
}
