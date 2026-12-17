using System.Text;
using Meshstead.Skills;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Skills;

public class BundledSkillsTests
{
    [Fact]
    public void ships_both_meshstead_bundled_skills_with_valid_names_and_limits()
    {
        IBundledSkills bundled = new MeshsteadBundledSkills();

        bundled.All.Select(s => s.Name).ShouldBe(
            [MeshsteadBundledSkills.GuideName, MeshsteadBundledSkills.IntegrationsName]);

        foreach (var skill in bundled.All)
        {
            SkillStore.LegalName(skill.Name).ShouldBeTrue($"{skill.Name} must be a legal SkillName");
            skill.Description.ShouldNotBeNullOrWhiteSpace();
            skill.Description.Length.ShouldBeLessThanOrEqualTo(SkillLimits.MaxDescriptionChars);
            skill.Description.ShouldNotContain("\n");
            skill.Description.ShouldNotContain("\r");

            skill.Body.ShouldNotBeNullOrWhiteSpace();
            Encoding.UTF8.GetByteCount(skill.Body).ShouldBeLessThanOrEqualTo(SkillLimits.MaxBodyBytes);
            skill.Body.ShouldContain(MeshsteadBundledSkills.Version);
            skill.Files.ShouldNotBeNull();
        }
    }

    [Fact]
    public void meshstead_guide_covers_menus_security_walls_memory_yolo_and_core_features()
    {
        var guide = new MeshsteadBundledSkills().All.Single(s => s.Name == MeshsteadBundledSkills.GuideName);

        // Settings & Admin menu map
        guide.Body.ShouldContain("Account & Channels");
        guide.Body.ShouldContain("Jobs");
        guide.Body.ShouldContain("Knowledge, Memory & Skills");
        guide.Body.ShouldContain("Integrations & Credentials");
        guide.Body.ShouldContain("OAuth apps");
        guide.Body.ShouldContain("Webhooks");
        guide.Body.ShouldContain("LAN Bridges");
        guide.Body.ShouldContain("device_mcp_*");
        guide.Body.ShouldContain("--profile lan-bridge");
        guide.Body.ShouldContain("Workspace & Network");
        guide.Body.ShouldContain("Safety & Approvals");
        guide.Body.ShouldContain("Members & Rooms");
        guide.Body.ShouldContain("Agents, Models & Usage");
        guide.Body.ShouldContain("Providers");
        guide.Body.ShouldContain("Capabilities");
        guide.Body.ShouldContain("Usage");

        // Core architecture & safety features
        guide.Body.ShouldContain("Wall 1");
        guide.Body.ShouldContain("Wall 2");
        guide.Body.ShouldContain("Wall 3");
        guide.Body.ShouldContain("People Cards");
        guide.Body.ShouldContain("External memory");
        guide.Body.ShouldContain("ExcludePrivateChatsFromSharedMemory");
        guide.Body.ShouldContain("AllowMemberYolo");
        guide.Body.ShouldContain("danger:delete-all");
        guide.Body.ShouldContain("danger:force-push");
        guide.Body.ShouldContain("Reasoning Effort");
        guide.Body.ShouldContain("scratchpad");
        guide.Body.ShouldContain("render_card");
        guide.Body.ShouldContain("knowledge_search");
        guide.Body.ShouldContain("board_list");
        guide.Body.ShouldContain("card_dispatch");
        guide.Body.ShouldContain("jobs_list");
        guide.Body.ShouldNotContain("job_list");
        guide.Body.ShouldContain("job_manage");
        guide.Body.ShouldContain("meshstead-node");
        guide.Body.ShouldContain("device_status");
        guide.Body.ShouldContain("device_cua");
        guide.Body.ShouldContain("independent of `screen:` policy");
        guide.Body.ShouldContain("Sent, effect not verified");
        guide.Body.ShouldContain("install-node.sh");
        guide.Body.ShouldContain("install-node.ps1");
        guide.Body.ShouldContain("https://github.com/jeffcj/meshstead-releases/releases");
        guide.Body.ShouldContain("./scripts/build-node.sh");
        guide.Body.ShouldContain("cua-driver");
        guide.Body.ShouldContain("meshstead-node cua doctor");
        guide.Body.ShouldContain("meshstead-node policy set-cua lease");
        guide.Body.ShouldContain("meshstead-node cua revoke");
        guide.Body.ShouldContain("delivery_mode: \"background\"");
    }

    [Fact]
    public void meshstead_integrations_covers_providers_mail_cal_channels_mcp_ha_vault_and_ssh()
    {
        var integrations = new MeshsteadBundledSkills().All.Single(s => s.Name == MeshsteadBundledSkills.IntegrationsName);

        // AI Providers & admin_request_config
        integrations.Body.ShouldContain("Ollama");
        integrations.Body.ShouldContain("LM Studio");
        integrations.Body.ShouldContain("ChatGPT Sign-In");
        integrations.Body.ShouldContain("admin_request_config");
        integrations.Body.ShouldContain("live connection test");

        // Mail & Calendar (Google OAuth + IMAP/SMTP + CalDAV + Fastmail)
        integrations.Body.ShouldContain("Google OAuth");
        integrations.Body.ShouldContain("IMAP/SMTP");
        integrations.Body.ShouldContain("CalDAV");
        integrations.Body.ShouldContain("imap.fastmail.com:993");
        integrations.Body.ShouldContain("smtp.fastmail.com:465");
        integrations.Body.ShouldContain("https://caldav.fastmail.com/");
        integrations.Body.ShouldContain("Integrations & Credentials → Mail & Calendar");
        integrations.Body.ShouldContain("request_mail_calendar_config");

        // Channels, MCP, Home Assistant, Browser Vault, SSH
        integrations.Body.ShouldContain("Telegram");
        integrations.Body.ShouldContain("Discord");
        integrations.Body.ShouldContain("Slack");
        integrations.Body.ShouldContain("hot-reload");
        integrations.Body.ShouldContain("stdio");
        integrations.Body.ShouldContain("oauth");
        integrations.Body.ShouldContain("home_assistant");
        integrations.Body.ShouldContain("request_credentials");
        integrations.Body.ShouldContain("vault_fill");
        integrations.Body.ShouldContain("ssh_key_generate");
        integrations.Body.ShouldContain("network_allow_endpoints");
        integrations.Body.ShouldContain("tool_search");
        integrations.Body.ShouldNotContain("mcp_tool_search");
        integrations.Body.ShouldContain("ui://");
        integrations.Body.ShouldContain("SEP-1865");
        integrations.Body.ShouldContain("application/vnd.meshstead.card+json");

        // GitHub PAT vs OAuth App guidance
        integrations.Body.ShouldContain("Fine-grained PAT");
        integrations.Body.ShouldContain("OAuth apps");
        integrations.Body.ShouldContain("/api/oauth/connections/github/callback");
        integrations.Body.ShouldContain("gh run");
        integrations.Body.ShouldContain("admin_inspect_harness");
        integrations.Body.ShouldContain("oauthApps");
    }

    [Fact]
    public void platform_prompt_points_agents_to_bundled_meshstead_skills()
    {
        var core = PlatformPrompt.For([SkillTools.View], toolsOffered: true)
            .Single(b => b.Key == PlatformPrompt.CoreKey)
            .Text;

        core.ShouldContain(
            "When asked how Meshstead works or how to connect an integration, read the relevant bundled `meshstead-*` skill with `skill_view` before answering instead of guessing from tool names.");
    }
}
