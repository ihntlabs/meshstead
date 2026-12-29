using System.Net;
using System.Text;
using Marten;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;
using Meshstead.Skills;
using Meshstead.Tools.Admin;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Mvc;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Admin;

[Collection("meshstead")]
public class OnboardingQuickstartTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void StubModelsOk(params string[] models)
    {
        var items = string.Join(",", models.Select(m => $$"""{"id":"{{m}}","object":"model"}"""));
        var json = $$"""{"object":"list","data":[{{items}}]}""";
        f.Provider.Handle((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }));
    }

    [Fact]
    public async Task non_admin_is_forbidden_and_persists_nothing()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        var member = await f.AddPersonAsync(setup.PersonId, "Member");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(403);
        });

        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();
        (await q.LoadAsync<StoredProvider>("ollama")).ShouldBeNull();
    }

    [Fact]
    public async Task ssrf_and_preset_url_pinning_refuse_malicious_urls_without_persisting()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        f.Ha.Resolver.Answer("phishing.attacker.test", "93.184.216.34");
        f.Ha.Resolver.Answer("public.example.test", "93.184.216.35");

        // 1. Cloud metadata IP refused (400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "local",
                BaseUrl: "http://169.254.169.254/latest/meta-data",
                Model: "llama3"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });

        // 2. Cloud metadata hostname refused (400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "local",
                BaseUrl: "http://metadata.google.internal/v1",
                Model: "llama3"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });

        // 3. Pinned hosted preset refuses mismatched custom BaseUrl (anti-phishing)
        foreach (var preset in new[] { "anthropic", "openai", "openrouter", "gemini" })
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.Post.Json(new OnboardingQuickstartRequest(
                    PresetId: preset,
                    BaseUrl: "https://phishing.attacker.test/v1",
                    ApiKey: "sk-quickstart-key-12345678"))
                    .ToUrl("/api/admin/onboarding/quickstart");
                s.StatusCodeShouldBe(400);
            });
            var problem = (await res.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull();
            problem.Title.ShouldBe(SubmitAdminConfigRequestEndpoint.PresetUrlOverrideMessage);
        }

        // 4. Keyless public host refused (400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "custom",
                ProviderName: "public-nokey",
                BaseUrl: "https://public.example.test/v1",
                Model: "gpt-4o"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });

        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();
        (await q.Query<StoredProvider>().CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task failed_connection_test_scrubs_secret_and_persists_nothing()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        const string secretKey = "sk-super-secret-onboarding-key-9999";

        f.Provider.Handle((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent($"Invalid API key provided: {secretKey}", Encoding.UTF8, "text/plain"),
        }));

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "openai",
                ApiKey: secretKey))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });

        var body = await res.ReadAsTextAsync();
        body.ShouldNotContain(secretKey);

        await using var q = f.Query();
        (await q.LoadAsync<StoredProvider>("openai")).ShouldBeNull();
        (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();
    }

    [Fact]
    public async Task keyless_local_ollama_saves_provider_and_wires_jules_with_day0_toolset()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        StubModelsOk("qwen2.5:14b", "llama3.2:latest");

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                ProviderName: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(200);
        });

        var outcome = (await res.ReadAsJsonAsync<OnboardingQuickstartOutcome>()).ShouldNotBeNull();
        outcome.Provider.ShouldBe("ollama");
        outcome.Model.ShouldBe("qwen2.5:14b");
        outcome.AgentId.ShouldBe("jules");
        outcome.CreatedAgent.ShouldBeTrue();
        outcome.ModelCount.ShouldBe(2);

        await using var q = f.Query();
        var provider = (await q.LoadAsync<StoredProvider>("ollama")).ShouldNotBeNull();
        provider.Kind.ShouldBe(ProviderKinds.OpenAiCompatible);
        provider.BaseUrl.ShouldBe("http://localhost:11434/v1");
        provider.ProtectedKey.ShouldBeNull();
        provider.KeyLast4.ShouldBeNull();

        var agent = (await q.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
        agent.DisplayName.ShouldBe("Jules");
        agent.Provider.ShouldBe("ollama");
        agent.Model.ShouldBe("qwen2.5:14b");
        agent.Soul.ShouldNotBeNullOrWhiteSpace();
        // Full Day-0 generalist + admin setup toolset
        agent.Tools.ShouldContain(AdminRequestConfigTool.Name);
        agent.Tools.ShouldContain(AdminInspectHarnessTool.Name);
        agent.Tools.ShouldContain(AdminManageCapabilitiesTool.Name);
        agent.Tools.ShouldContain(AdminManageMcpTool.Name);
        agent.Tools.ShouldContain(AdminManageBoardsTool.Name);
        agent.Tools.ShouldContain("web_search");
        agent.Tools.ShouldContain("memory_save");
        agent.Tools.ShouldContain("device_status");
        agent.Tools.ShouldContain(SkillTools.View);
        agent.Tools.ShouldContain(SkillTools.Manage);
    }

    [Theory]
    [InlineData("Friday", "friday")]
    [InlineData("Home Helper", "home-helper")]
    [InlineData("  My   Cool_Bot!! ", "my-cool-bot")]
    [InlineData("42 Assistant", "a-42-assistant")]
    [InlineData("7", "a-7")]
    [InlineData("X", "jules")]
    [InlineData("!!!", "jules")]
    [InlineData("   ", "jules")]
    [InlineData("🤖", "jules")]
    public void slugify_agent_id_produces_valid_slugs_or_falls_back_to_default(string displayName, string expected)
    {
        var slug = OnboardingQuickstartEndpoint.SlugifyAgentId(displayName);
        slug.ShouldBe(expected);
        AgentId.IsValid(slug).ShouldBeTrue();
    }

    [Fact]
    public void slugify_agent_id_clamps_long_names_to_32_chars_without_trailing_dash()
    {
        var slug = OnboardingQuickstartEndpoint.SlugifyAgentId("Very Long Starter Agent Display Name Exceeding Thirty Two Characters");
        slug.Length.ShouldBeInRange(2, 32);
        slug.ShouldNotEndWith("-");
        AgentId.IsValid(slug).ShouldBeTrue();
    }

    [Fact]
    public async Task custom_display_name_derives_agent_id_when_omitted_and_rejects_invalid_explicit_agent_id()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        StubModelsOk("qwen2.5:14b");

        // Omitted AgentId + custom display name -> derived slug "home-helper"
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                ProviderName: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b",
                AgentDisplayName: "Home Helper"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(200);
        });

        var outcome = (await res.ReadAsJsonAsync<OnboardingQuickstartOutcome>()).ShouldNotBeNull();
        outcome.AgentId.ShouldBe("home-helper");
        outcome.CreatedAgent.ShouldBeTrue();

        await using (var q = f.Query())
        {
            var agent = (await q.LoadAsync<AgentDefinition>("home-helper")).ShouldNotBeNull();
            agent.DisplayName.ShouldBe("Home Helper");
            agent.Tools.ShouldContain(SkillTools.View);
            agent.Tools.ShouldContain(SkillTools.Manage);
            (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();
        }

        // Explicitly supplied invalid AgentId is still rejected with 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                ProviderName: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b",
                AgentId: "1-bad-slug",
                AgentDisplayName: "Friday"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task cloud_preset_encrypts_key_pins_canonical_url_and_updates_existing_jules_idempotently()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        StubModelsOk("gpt-5.2", "gpt-4o");
        const string apiKey = "sk-live-quickstart-secret-7890";

        // First call creates provider + starter agent jules
        var res1 = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "openai",
                ApiKey: apiKey))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(200);
        });

        var outcome1 = (await res1.ReadAsJsonAsync<OnboardingQuickstartOutcome>()).ShouldNotBeNull();
        outcome1.Provider.ShouldBe("openai");
        outcome1.Model.ShouldBe("gpt-5.2");
        outcome1.AgentId.ShouldBe("jules");
        outcome1.CreatedAgent.ShouldBeTrue();

        await using (var q = f.Query())
        {
            var provider = (await q.LoadAsync<StoredProvider>("openai")).ShouldNotBeNull();
            provider.BaseUrl.ShouldBe("https://api.openai.com/v1");
            provider.Kind.ShouldBe(ProviderKinds.OpenAiCompatible);
            provider.ProtectedKey.ShouldNotBeNullOrWhiteSpace();
            provider.ProtectedKey.ShouldNotContain(apiKey);
            provider.KeyLast4.ShouldBe("7890");
        }

        // Second call with a different preset updates existing jules cleanly (CreatedAgent == false)
        StubModelsOk("claude-sonnet-4-6");
        var res2 = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "anthropic",
                ApiKey: "sk-ant-quickstart-secret-4321"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(200);
        });

        var outcome2 = (await res2.ReadAsJsonAsync<OnboardingQuickstartOutcome>()).ShouldNotBeNull();
        outcome2.Provider.ShouldBe("anthropic");
        outcome2.Model.ShouldBe("claude-sonnet-4-6");
        outcome2.AgentId.ShouldBe("jules");
        outcome2.CreatedAgent.ShouldBeFalse();

        await using (var q = f.Query())
        {
            var agent = (await q.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Provider.ShouldBe("anthropic");
            agent.Model.ShouldBe("claude-sonnet-4-6");
        }
    }

    [Fact]
    public async Task chatgpt_preset_requires_completed_sign_in_then_wires_starter_agent()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        var orgId = await f.OrgOfAsync(setup.PersonId);

        // Before sign-in: refused with 400
        var beforeRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(PresetId: "chatgpt"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });
        var problem = (await beforeRes.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull();
        problem.Title.ShouldBe(OnboardingQuickstartEndpoint.ChatGptSignInRequiredMessage);

        // Seed a completed ChatGPT sign-in
        var accounts = f.Host.Services.GetRequiredService<ChatGptAccounts>();
        var minted = f.ChatGptAuth.Mint();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var (saved, _) = await accounts.CompleteSignInAsync(session, orgId, "chatgpt", minted, replacing: null, CancellationToken.None);
            saved.ShouldBeTrue();
            session.Store(new StoredProvider
            {
                Id = "chatgpt",
                OrgId = orgId,
                Kind = ProviderKinds.ChatGptAccount,
                UpdatedAt = f.Clock.GetUtcNow(),
                UpdatedBy = setup.PersonId,
            });
            await session.SaveChangesAsync();
        }

        // Now quickstart succeeds and wires jules to the signed-in ChatGPT account
        var okRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(PresetId: "chatgpt", Model: "gpt-5.2"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(200);
        });

        var outcome = (await okRes.ReadAsJsonAsync<OnboardingQuickstartOutcome>()).ShouldNotBeNull();
        outcome.Provider.ShouldBe("chatgpt");
        outcome.Model.ShouldBe("gpt-5.2");
        outcome.AgentId.ShouldBe("jules");
        outcome.CreatedAgent.ShouldBeTrue();

        await using var q = f.Query();
        var agent = (await q.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
        agent.Provider.ShouldBe("chatgpt");
        agent.Model.ShouldBe("gpt-5.2");
    }

    [Fact]
    public async Task quickstart_without_workspace_network_mode_leaves_org_untouched()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        var orgId = await f.OrgOfAsync(setup.PersonId);
        StubModelsOk("qwen2.5:14b");

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                ProviderName: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(200);
        });

        var outcome = (await res.ReadAsJsonAsync<OnboardingQuickstartOutcome>()).ShouldNotBeNull();
        outcome.WorkspaceNetworkMode.ShouldBeNull();

        await using var q = f.Query();
        var org = (await q.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
        org.GetWorkspaceNetworkMode().ShouldBe(WorkspaceNetworkMode.Full);
        org.WorkspaceNetworkOff.ShouldBeFalse();
        org.WorkspaceNetworkRestricted.ShouldBeFalse();
        org.WorkspaceNetworkPresets.ShouldBeEmpty();

        var networkAudits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == orgId
                && (a.Kind == OrgAuditKind.WorkspaceNetworkOn
                    || a.Kind == OrgAuditKind.WorkspaceNetworkOff
                    || a.Kind == OrgAuditKind.WorkspaceNetworkAllowlist))
            .ToListAsync();
        networkAudits.ShouldBeEmpty();

        var checklistRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/onboarding");
            s.StatusCodeShouldBe(200);
        });
        var checklist = (await checklistRes.ReadAsJsonAsync<OnboardingChecklistView>()).ShouldNotBeNull();
        checklist.HasReviewedWorkspaceNetwork.ShouldBeFalse();
    }

    [Fact]
    public async Task quickstart_with_allowlist_persists_presets_audits_cascades_and_marks_onboarding_reviewed()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        var orgId = await f.OrgOfAsync(setup.PersonId);
        StubModelsOk("qwen2.5:14b");

        OnboardingQuickstartOutcome? outcome = null;
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                var res = await f.Host.Scenario(s =>
                {
                    s.AsPerson(setup.PersonId);
                    s.Post.Json(new OnboardingQuickstartRequest(
                        PresetId: "ollama",
                        ProviderName: "ollama",
                        BaseUrl: "http://localhost:11434/v1",
                        Model: "qwen2.5:14b",
                        WorkspaceNetworkMode: "allowlist",
                        WorkspaceNetworkPresets: ["packages", "github", "containers"]))
                        .ToUrl("/api/admin/onboarding/quickstart");
                    s.StatusCodeShouldBe(200);
                });
                outcome = await res.ReadAsJsonAsync<OnboardingQuickstartOutcome>();
            }));

        outcome.ShouldNotBeNull();
        outcome.WorkspaceNetworkMode.ShouldBe("allowlist");
        tracked.Sent.MessagesOf<WorkspaceNetworkTurnedOff>().ShouldContain(m => m.OrgId == orgId);

        await using var q = f.Query();
        var org = (await q.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
        org.GetWorkspaceNetworkMode().ShouldBe(WorkspaceNetworkMode.Allowlist);
        org.WorkspaceNetworkOff.ShouldBeFalse();
        org.WorkspaceNetworkRestricted.ShouldBeTrue();
        org.WorkspaceNetworkPresets.ShouldBe(["packages", "github", "containers"]);

        var audits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == orgId && a.Kind == OrgAuditKind.WorkspaceNetworkAllowlist)
            .ToListAsync();
        audits.Count.ShouldBe(1);
        audits[0].Actor.ShouldBe(setup.PersonId);

        var checklistRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/onboarding");
            s.StatusCodeShouldBe(200);
        });
        var checklist = (await checklistRes.ReadAsJsonAsync<OnboardingChecklistView>()).ShouldNotBeNull();
        checklist.HasReviewedWorkspaceNetwork.ShouldBeTrue();
    }

    [Fact]
    public async Task quickstart_rejects_invalid_workspace_network_config_before_testing_provider_or_persisting()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        var orgId = await f.OrgOfAsync(setup.PersonId);
        var providerCalls = 0;
        f.Provider.Handle((_, _) =>
        {
            providerCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"object":"list","data":[{"id":"m1","object":"model"}]}""", Encoding.UTF8, "application/json"),
            });
        });

        // 1. Presets without mode -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b",
                WorkspaceNetworkPresets: ["packages"]))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });

        // 2. Invalid mode -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b",
                WorkspaceNetworkMode: "invalid-mode"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });

        // 3. Invalid preset -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b",
                WorkspaceNetworkMode: "allowlist",
                WorkspaceNetworkPresets: ["unknown-preset"]))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(400);
        });

        providerCalls.ShouldBe(0);

        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();
        (await q.LoadAsync<StoredProvider>("ollama")).ShouldBeNull();
        var org = (await q.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
        org.GetWorkspaceNetworkMode().ShouldBe(WorkspaceNetworkMode.Full);
    }

    [Fact]
    public async Task quickstart_allowlist_without_presets_preserves_existing_presets_and_defaults_when_empty()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        var orgId = await f.OrgOfAsync(setup.PersonId);
        StubModelsOk("qwen2.5:14b");

        // Pre-seed custom preset list on org before quickstart
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var org = (await session.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
            org.WorkspaceNetworkPresets = ["containers"];
            session.Store(org);
            await session.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new OnboardingQuickstartRequest(
                PresetId: "ollama",
                ProviderName: "ollama",
                BaseUrl: "http://localhost:11434/v1",
                Model: "qwen2.5:14b",
                WorkspaceNetworkMode: "allowlist"))
                .ToUrl("/api/admin/onboarding/quickstart");
            s.StatusCodeShouldBe(200);
        });

        await using var q = f.Query();
        var updated = (await q.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
        updated.GetWorkspaceNetworkMode().ShouldBe(WorkspaceNetworkMode.Allowlist);
        updated.WorkspaceNetworkPresets.ShouldBe(["containers"]);
    }

    [Fact]
    public async Task quickstart_with_full_mode_records_review_audit_without_cutting_relays()
    {
        var setup = await f.SetupOrgAsync("Admin", "Acme");
        var orgId = await f.OrgOfAsync(setup.PersonId);
        StubModelsOk("qwen2.5:14b");

        OnboardingQuickstartOutcome? outcome = null;
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                var res = await f.Host.Scenario(s =>
                {
                    s.AsPerson(setup.PersonId);
                    s.Post.Json(new OnboardingQuickstartRequest(
                        PresetId: "ollama",
                        ProviderName: "ollama",
                        BaseUrl: "http://localhost:11434/v1",
                        Model: "qwen2.5:14b",
                        WorkspaceNetworkMode: "full"))
                        .ToUrl("/api/admin/onboarding/quickstart");
                    s.StatusCodeShouldBe(200);
                });
                outcome = await res.ReadAsJsonAsync<OnboardingQuickstartOutcome>();
            }));

        outcome.ShouldNotBeNull();
        outcome.WorkspaceNetworkMode.ShouldBe("full");
        tracked.Sent.MessagesOf<WorkspaceNetworkTurnedOff>().ShouldBeEmpty();

        await using var q = f.Query();
        var org = (await q.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
        org.GetWorkspaceNetworkMode().ShouldBe(WorkspaceNetworkMode.Full);

        var audits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == orgId && a.Kind == OrgAuditKind.WorkspaceNetworkOn)
            .ToListAsync();
        audits.Count.ShouldBe(1);
        audits[0].Actor.ShouldBe(setup.PersonId);

        var checklistRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/onboarding");
            s.StatusCodeShouldBe(200);
        });
        var checklist = (await checklistRes.ReadAsJsonAsync<OnboardingChecklistView>()).ShouldNotBeNull();
        checklist.HasReviewedWorkspaceNetwork.ShouldBeTrue();
    }
}
