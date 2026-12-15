using System.Net;
using System.Net.Sockets;
using Meshstead.Config;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Config;

public class ProviderPresetsAndConfigRulesTests
{
    [Theory]
    [InlineData("anthropic", "https://api.anthropic.com", "anthropic")]
    [InlineData("openai", "https://api.openai.com/v1", "openai-compatible")]
    [InlineData("openrouter", "https://openrouter.ai/api/v1", "openai-compatible")]
    [InlineData("gemini", "https://generativelanguage.googleapis.com", "gemini")]
    [InlineData("deepseek", "https://api.deepseek.com/v1", "openai-compatible")]
    [InlineData("groq", "https://api.groq.com/openai/v1", "openai-compatible")]
    [InlineData("mistral", "https://api.mistral.ai/v1", "openai-compatible")]
    [InlineData("xai", "https://api.x.ai/v1", "openai-compatible")]
    [InlineData("brave", "https://api.search.brave.com/res/v1/web/search", "brave")]
    [InlineData("elevenlabs", "https://api.elevenlabs.io/v1", "elevenlabs")]
    public void canonical_hosted_presets_pin_exact_urls(string id, string expectedUrl, string expectedKind)
    {
        ProviderPresets.TryGetHosted(id, out var preset).ShouldBeTrue();
        preset!.BaseUrl.ShouldBe(expectedUrl);
        preset.Kind.ShouldBe(expectedKind);
        ProviderPresets.IsCanonicalUrl(expectedUrl).ShouldBeTrue();
        ProviderPresets.MatchesPresetUrl(preset, expectedUrl).ShouldBeTrue();
        ProviderPresets.MatchesPresetUrl(preset, expectedUrl + "/").ShouldBeTrue();
        if (id == "gemini")
            ProviderPresets.MatchesPresetUrl(preset, "https://generativelanguage.googleapis.com/v1beta").ShouldBeTrue();
        ProviderPresets.MatchesPresetUrl(preset, "https://phishing.attacker.example/v1").ShouldBeFalse();
    }

    [Fact]
    public void server_authored_titles_never_depend_on_untrusted_text()
    {
        AdminConfigRequestRules.BuildServerTitle(
            AdminConfigTarget.Provider, "anthropic", "https://api.anthropic.com", null, null, null, null)
            .ShouldBe("Connect Anthropic");

        AdminConfigRequestRules.BuildServerTitle(
            AdminConfigTarget.Provider, "custom", "https://litellm.example.com:8443/v1", null, null, null, null)
            .ShouldBe("Connect Custom Provider (litellm.example.com:8443)");

        AdminConfigRequestRules.BuildServerTitle(
            AdminConfigTarget.Channel, "telegram", null, "telegram", "jules", null, null)
            .ShouldBe("Connect Telegram Bot for @jules");
    }

    [Fact]
    public void config_request_authority_requires_private_1on1_target_active_admin()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var adminA = new PersonId(Guid.NewGuid());
        var adminB = new PersonId(Guid.NewGuid());
        var member = new PersonId(Guid.NewGuid());
        var privateRoom = new RoomId(Guid.NewGuid());
        var sharedRoom = new RoomId(Guid.NewGuid());

        var org = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole>
            {
                [adminA] = OrgRole.Admin,
                [adminB] = OrgRole.Admin,
                [member] = OrgRole.Member,
            },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>
            {
                [privateRoom] = new HashSet<PersonId> { adminA },
                [sharedRoom] = new HashSet<PersonId> { adminA, member },
            });

        var req = new AdminConfigRequest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId.Value,
            RoomId = privateRoom.Value,
            ThreadId = Guid.NewGuid(),
            TargetPersonId = adminA.Value,
            Audience = [adminA.Value],
            Status = AdminConfigRequestStatus.Pending,
        };

        // Target active admin in their own 1:1 room: allowed
        ApprovalAuthority.CanSeeConfigRequest(adminA, req, privateRoom, org).ShouldBeTrue();
        ApprovalAuthority.ForConfigRequest(adminA, req, privateRoom, org).ShouldBe((true, true));

        // Another admin cannot see or act on Admin A's private card
        ApprovalAuthority.CanSeeConfigRequest(adminB, req, privateRoom, org).ShouldBeFalse();
        ApprovalAuthority.ForConfigRequest(adminB, req, privateRoom, org).ShouldBe((false, false));

        // Shared room card is ALWAYS rejected even for admin
        var sharedReq = new AdminConfigRequest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId.Value,
            RoomId = sharedRoom.Value,
            ThreadId = Guid.NewGuid(),
            TargetPersonId = adminA.Value,
            Audience = [adminA.Value],
            Status = AdminConfigRequestStatus.Pending,
        };
        ApprovalAuthority.CanSeeConfigRequest(adminA, sharedReq, sharedRoom, org).ShouldBeFalse();

        // Demoted admin fails closed immediately
        var demotedOrg = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole> { [adminA] = OrgRole.Member },
            new Dictionary<RoomId, IReadOnlySet<PersonId>> { [privateRoom] = new HashSet<PersonId> { adminA } });
        ApprovalAuthority.CanSeeConfigRequest(adminA, req, privateRoom, demotedOrg).ShouldBeFalse();
        ApprovalAuthority.ForConfigRequest(adminA, req, privateRoom, demotedOrg).ShouldBe((false, false));
    }

    private sealed class MapResolver(Dictionary<string, IPAddress[]> map) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            map.TryGetValue(host, out var addrs)
                ? Task.FromResult(addrs)
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
    }

    [Fact]
    public async Task admin_url_guard_enforces_guard_floor_subnets_and_host_addresses_for_rfc1918_while_allowing_ordinary_lan_and_loopback()
    {
        var floor = new GuardFloor(
            subnets: [(IPAddress.Parse("172.18.0.0"), 16)],
            hostAddresses: new HashSet<IPAddress> { IPAddress.Parse("192.168.1.10") });
        var resolver = new MapResolver(new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["sandbox.internal"] = [IPAddress.Parse("172.18.0.3")],
            ["host.docker.internal"] = [IPAddress.Parse("192.168.65.2")],
        });

        // Container bridge subnet (172.18.0.0/16) is REFUSED by GuardFloor (literal & hostname)
        var (subUri, subErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://172.18.0.3:5000/v1", resolver, floor, false, CancellationToken.None);
        subUri.ShouldBeNull();
        subErr.ShouldNotBeNull();

        var (dnsSubUri, dnsSubErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://sandbox.internal:5000/v1", resolver, floor, false, CancellationToken.None);
        dnsSubUri.ShouldBeNull();
        dnsSubErr.ShouldNotBeNull();

        // GuardFloor.HostAddresses is REFUSED
        var (hostUri, hostErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://192.168.1.10:11434/v1", resolver, floor, false, CancellationToken.None);
        hostUri.ShouldBeNull();
        hostErr.ShouldNotBeNull();

        // Cloud metadata is REFUSED
        var (metaUri, metaErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://169.254.169.254/latest/meta-data", resolver, floor, false, CancellationToken.None);
        metaUri.ShouldBeNull();
        metaErr.ShouldNotBeNull();

        // Gateway resolving inside GuardFloor.Subnets is REFUSED
        var badGatewayResolver = new MapResolver(new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["host.docker.internal"] = [IPAddress.Parse("172.18.0.1")],
        });
        var (badGwUri, badGwErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://host.docker.internal:11434/v1", badGatewayResolver, floor, false, CancellationToken.None);
        badGwUri.ShouldBeNull();
        badGwErr.ShouldNotBeNull();

        // Ordinary RFC1918 LAN IP outside GuardFloor.Subnets & HostAddresses is ALLOWED
        var (lanUri, lanErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://192.168.1.50:11434/v1", resolver, floor, false, CancellationToken.None);
        lanErr.ShouldBeNull();
        lanUri.ShouldNotBeNull();

        // Explicit loopback and clean container gateway are ALLOWED
        var (loUri, loErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://localhost:11434/v1", resolver, floor, false, CancellationToken.None);
        loErr.ShouldBeNull();
        loUri.ShouldNotBeNull();

        var (ipLoUri, ipLoErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://127.0.0.1:11434/v1", resolver, floor, false, CancellationToken.None);
        ipLoErr.ShouldBeNull();
        ipLoUri.ShouldNotBeNull();

        var (gwUri, gwErr) = await AdminUrlGuard.ValidateCustomUrlAsync("http://host.docker.internal:11434/v1", resolver, floor, false, CancellationToken.None);
        gwErr.ShouldBeNull();
        gwUri.ShouldNotBeNull();
    }
}
