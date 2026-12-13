using Meshstead.Config;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Config;

public class ProviderPresetsAndConfigRulesTests
{
    [Theory]
    [InlineData("anthropic", "https://api.anthropic.com", "anthropic")]
    [InlineData("openai", "https://api.openai.com/v1", "openai-compatible")]
    [InlineData("openrouter", "https://openrouter.ai/api/v1", "openai-compatible")]
    [InlineData("gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "openai-compatible")]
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
}
