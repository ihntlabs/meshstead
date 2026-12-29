using System.Net;
using System.Text;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Core.SystemMail;
using Meshstead.Devices;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Mvc;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Admin;

[Collection("meshstead")]
public class OnboardingAndProviderTestTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task org_settings_get_and_rename_updates_org_and_writes_audit()
    {
        var setup = await f.SetupOrgAsync("Admin", "Initial Org");
        var member = await f.AddPersonAsync(setup.PersonId, "Member");

        // Non-admin is forbidden
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Get.Url("/api/admin/org");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Put.Json(new RenameOrgRequest("Hacked")).ToUrl("/api/admin/org");
            s.StatusCodeShouldBe(403);
        });

        // Admin gets current org
        var getRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/org");
            s.StatusCodeShouldBe(200);
        });
        var initial = await getRes.ReadAsJsonAsync<OrgSettingsView>();
        initial.ShouldNotBeNull();
        initial.Name.ShouldBe("Initial Org");
        initial.ToolOutputRetentionDays.ShouldBe(Organization.DefaultToolOutputRetentionDays);
        initial.AuditRetentionDays.ShouldBe(Organization.DefaultAuditRetentionDays);

        // Non-admin is forbidden on dedicated retention endpoints too
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Put.Json(new ToolOutputRetentionRequest(90)).ToUrl("/api/admin/org/tool-output-retention");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Put.Json(new AuditRetentionRequest(90)).ToUrl("/api/admin/org/audit-retention");
            s.StatusCodeShouldBe(403);
        });

        // Missing or out-of-range tool output retention (null, < 0, > 3650) is refused with 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new ToolOutputRetentionRequest(null)).ToUrl("/api/admin/org/tool-output-retention");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new ToolOutputRetentionRequest(-1)).ToUrl("/api/admin/org/tool-output-retention");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new ToolOutputRetentionRequest(3651)).ToUrl("/api/admin/org/tool-output-retention");
            s.StatusCodeShouldBe(400);
        });

        // Missing or out-of-range audit retention (null, < 0, > 3650) is refused with 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new AuditRetentionRequest(null)).ToUrl("/api/admin/org/audit-retention");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new AuditRetentionRequest(-1)).ToUrl("/api/admin/org/audit-retention");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new AuditRetentionRequest(3651)).ToUrl("/api/admin/org/audit-retention");
            s.StatusCodeShouldBe(400);
        });

        // Blank name is refused with 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new RenameOrgRequest("   ")).ToUrl("/api/admin/org");
            s.StatusCodeShouldBe(400);
        });

        // Admin updates tool output retention via dedicated endpoint -> records ToolOutputRetentionUpdated without touching org name
        var putRetRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new ToolOutputRetentionRequest(90)).ToUrl("/api/admin/org/tool-output-retention");
            s.StatusCodeShouldBe(200);
        });
        var afterRet = (await putRetRes.ReadAsJsonAsync<ToolOutputRetentionView>()).ShouldNotBeNull();
        afterRet.ToolOutputRetentionDays.ShouldBe(90);

        // Admin renames org -> leaves retention at 90 days
        var putRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new RenameOrgRequest("  Acme Workspace  ")).ToUrl("/api/admin/org");
            s.StatusCodeShouldBe(200);
        });
        var updated = await putRes.ReadAsJsonAsync<OrgSettingsView>();
        updated.ShouldNotBeNull();
        updated.Id.ShouldBe(initial.Id);
        updated.Name.ShouldBe("Acme Workspace");
        updated.ToolOutputRetentionDays.ShouldBe(90);

        // Admin sets retention to 0 (keep until chat deletion)
        var putZeroRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new ToolOutputRetentionRequest(0)).ToUrl("/api/admin/org/tool-output-retention");
            s.StatusCodeShouldBe(200);
        });
        var afterZero = (await putZeroRes.ReadAsJsonAsync<ToolOutputRetentionView>()).ShouldNotBeNull();
        afterZero.ToolOutputRetentionDays.ShouldBe(0);

        // Admin updates audit retention to 90 days, then back to 0 (keep indefinitely)
        var putAudit90Res = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new AuditRetentionRequest(90)).ToUrl("/api/admin/org/audit-retention");
            s.StatusCodeShouldBe(200);
        });
        var afterAudit90 = (await putAudit90Res.ReadAsJsonAsync<AuditRetentionView>()).ShouldNotBeNull();
        afterAudit90.AuditRetentionDays.ShouldBe(90);

        var putAuditZeroRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new AuditRetentionRequest(0)).ToUrl("/api/admin/org/audit-retention");
            s.StatusCodeShouldBe(200);
        });
        var afterAuditZero = (await putAuditZeroRes.ReadAsJsonAsync<AuditRetentionView>()).ShouldNotBeNull();
        afterAuditZero.AuditRetentionDays.ShouldBe(0);

        await using var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var audits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == initial.Id && a.Kind == OrgAuditKind.OrgRenamed)
            .ToListAsync();
        audits.Count.ShouldBe(1);
        audits[0].Actor.ShouldBe(setup.PersonId);

        var retentionAudits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == initial.Id && a.Kind == OrgAuditKind.ToolOutputRetentionUpdated)
            .ToListAsync();
        retentionAudits.Count.ShouldBe(2);
        retentionAudits.ShouldAllBe(a => a.Actor == setup.PersonId);

        var auditRetentionAudits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == initial.Id && a.Kind == OrgAuditKind.AuditRetentionUpdated)
            .ToListAsync();
        auditRetentionAudits.Count.ShouldBe(2);
        auditRetentionAudits.ShouldAllBe(a => a.Actor == setup.PersonId);
    }

    [Fact]
    public async Task onboarding_checklist_tracks_state_and_dismisses()
    {
        var setup = await f.SetupOrgAsync("Admin", "Home");

        // Initial state: default org name ("Home"), no agent, 1 person, no system email; echo provider is in test config
        var res1 = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/onboarding");
            s.StatusCodeShouldBe(200);
        });
        var view1 = (await res1.ReadAsJsonAsync<OnboardingChecklistView>()).ShouldNotBeNull();
        view1.Dismissed.ShouldBeFalse();
        view1.HasProvider.ShouldBeTrue();
        view1.HasAgent.ShouldBeFalse();
        view1.HasNonDefaultOrgName.ShouldBeFalse();
        view1.HasInvitedSomeone.ShouldBeFalse();
        view1.HasSystemEmail.ShouldBeFalse();
        view1.HasChannel.ShouldBeFalse();
        view1.HasSearch.ShouldBeFalse();
        view1.HasMcpServer.ShouldBeFalse();
        view1.HasPairedDevice.ShouldBeFalse();
        view1.HasBoard.ShouldBeFalse();

        // Inactive/disabled/archived records must not flip the capability flags
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var org = await session.Query<Organization>().SingleAsync();
            session.Store(new ChannelConfig { Id = Guid.NewGuid(), OrgId = org.Id, ChannelId = "telegram", Enabled = false });
            session.Store(new McpServer { Id = Guid.NewGuid(), OrgId = org.Id, Slug = "disabled_mcp", Name = "Disabled", Enabled = false });
            session.Store(new UserDevice { Id = Guid.NewGuid(), OrgId = org.Id, PersonId = setup.PersonId, Name = "Old Laptop", TokenHash = "hash-old-laptop", RevokedAt = DateTimeOffset.UtcNow });
            session.Store(new WorkBoard { Id = Guid.NewGuid(), OrgId = org.Id, Name = "Old Board", NameKey = "old board", LiveNameKey = "old board|archived", Archived = true });
            await session.SaveChangesAsync();
        }

        var resInactive = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/onboarding");
            s.StatusCodeShouldBe(200);
        });
        var viewInactive = (await resInactive.ReadAsJsonAsync<OnboardingChecklistView>()).ShouldNotBeNull();
        viewInactive.HasChannel.ShouldBeFalse();
        viewInactive.HasSearch.ShouldBeFalse();
        viewInactive.HasMcpServer.ShouldBeFalse();
        viewInactive.HasPairedDevice.ShouldBeFalse();
        viewInactive.HasBoard.ShouldBeFalse();

        // Rename org, add person, add agent, enable system email, and seed active Day-0 capabilities
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new RenameOrgRequest("Johnson Family")).ToUrl("/api/admin/org");
            s.StatusCodeShouldBe(200);
        });
        await f.AddPersonAsync(setup.PersonId, "Amanda");

        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var org = await session.Query<Organization>().SingleAsync();
            session.Store(new AgentDefinition
            {
                Id = "helper",
                OrgId = org.Id,
                DisplayName = "Helper",
                Provider = "echo",
                Model = "echo-1",
            });
            session.Store(new SystemEmailSetting
            {
                OrgId = org.Id,
                Enabled = true,
                Host = "smtp.example.test",
                Port = 587,
                FromAddress = "noreply@example.test",
            });
            session.Store(new ChannelConfig { Id = Guid.NewGuid(), OrgId = org.Id, ChannelId = "discord", Enabled = true });
            session.Store(new SearchSetting { Id = org.Id, Kind = SearchSetting.Searxng, Url = "http://localhost:8080" });
            session.Store(new McpServer { Id = Guid.NewGuid(), OrgId = org.Id, Slug = "linear", Name = "Linear", Enabled = true });
            session.Store(new UserDevice { Id = Guid.NewGuid(), OrgId = org.Id, PersonId = setup.PersonId, Name = "My Laptop", TokenHash = "hash-my-laptop", RevokedAt = null });
            session.Store(new WorkBoard { Id = Guid.NewGuid(), OrgId = org.Id, Name = "Projects", NameKey = "projects", LiveNameKey = "projects", Archived = false });
            await session.SaveChangesAsync();
        }

        var res2 = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/onboarding");
            s.StatusCodeShouldBe(200);
        });
        var view2 = (await res2.ReadAsJsonAsync<OnboardingChecklistView>()).ShouldNotBeNull();
        view2.Dismissed.ShouldBeFalse();
        view2.HasProvider.ShouldBeTrue();
        view2.HasAgent.ShouldBeTrue();
        view2.HasNonDefaultOrgName.ShouldBeTrue();
        view2.HasInvitedSomeone.ShouldBeTrue();
        view2.HasSystemEmail.ShouldBeTrue();
        view2.HasChannel.ShouldBeTrue();
        view2.HasSearch.ShouldBeTrue();
        view2.HasMcpServer.ShouldBeTrue();
        view2.HasPairedDevice.ShouldBeTrue();
        view2.HasBoard.ShouldBeTrue();

        // Dismiss onboarding
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url("/api/admin/onboarding/dismiss");
            s.StatusCodeShouldBe(204);
        });

        var res3 = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/onboarding");
            s.StatusCodeShouldBe(200);
        });
        var view3 = (await res3.ReadAsJsonAsync<OnboardingChecklistView>()).ShouldNotBeNull();
        view3.Dismissed.ShouldBeTrue();
    }

    [Fact]
    public async Task test_provider_enforces_security_rules_and_tests_connection()
    {
        var setup = await f.SetupOrgAsync();
        f.Ha.Resolver.Answer("llm.example.test", "93.184.216.34");
        f.Ha.Resolver.Answer("evil.example.test", "93.184.216.35");

        // 1. Echo provider without name succeeds
        var echoRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new TestProviderRequest(null, ProviderKinds.Echo, null, null)).ToUrl("/api/admin/providers/test");
            s.StatusCodeShouldBe(200);
        });
        var echo = (await echoRes.ReadAsJsonAsync<ProviderTestResult>()).ShouldNotBeNull();
        echo.Ok.ShouldBeTrue();
        echo.ModelCount.ShouldBe(1);

        // 2. Config-sourced provider ("echo" in MeshsteadFixture) is refused with 400
        var configRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new TestProviderRequest("echo", ProviderKinds.OpenAiCompatible, "https://attacker.test/v1", "sk-12345678")).ToUrl("/api/admin/providers/test");
            s.StatusCodeShouldBe(400);
        });
        var configProblem = (await configRes.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull();
        configProblem.Title.ShouldBe(TestProviderEndpoint.ConfiguredProviderMessage);

        // 3. Stored provider: store one and test reusing key vs mismatching baseUrl
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var org = await session.Query<Organization>().SingleAsync();
            session.Store(new StoredProvider
            {
                Id = "local-llm",
                OrgId = org.Id,
                Kind = ProviderKinds.OpenAiCompatible,
                BaseUrl = "https://llm.example.test/v1/",
                ProtectedKey = protector.Protect("sk-secret-key-123456"),
                KeyLast4 = "3456",
            });
            await session.SaveChangesAsync();
        }

        // Omitting apiKey with a different BaseUrl is refused with 400 (prevents key exfiltration)
        var mismatchRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new TestProviderRequest("local-llm", ProviderKinds.OpenAiCompatible, "https://evil.example.test/v1", null))
                .ToUrl("/api/admin/providers/test");
            s.StatusCodeShouldBe(400);
        });
        var mismatchProblem = (await mismatchRes.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull();
        mismatchProblem.Title.ShouldBe(TestProviderEndpoint.StoredKeyMismatchMessage);

        // Omitting apiKey with a different Kind is also refused with 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new TestProviderRequest("local-llm", ProviderKinds.Anthropic, "https://llm.example.test/v1/", null))
                .ToUrl("/api/admin/providers/test");
            s.StatusCodeShouldBe(400);
        });

        // Omitting apiKey with matching Kind and normalized BaseUrl (without trailing slash) reuses stored key
        string? seenAuthHeader = null;
        f.Provider.Handle((req, _) =>
        {
            seenAuthHeader = req.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"object":"list","data":[{"id":"m1","object":"model"},{"id":"m2","object":"model"}]}""",
                    Encoding.UTF8, "application/json")
            });
        });

        var matchRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new TestProviderRequest("local-llm", ProviderKinds.OpenAiCompatible, "https://LLM.EXAMPLE.TEST/v1", null))
                .ToUrl("/api/admin/providers/test");
            s.StatusCodeShouldBe(200);
        });
        var matchResult = (await matchRes.ReadAsJsonAsync<ProviderTestResult>()).ShouldNotBeNull();
        matchResult.Ok.ShouldBeTrue();
        matchResult.ModelCount.ShouldBe(2);
        seenAuthHeader.ShouldBe("Bearer sk-secret-key-123456");
    }

    [Fact]
    public async Task setup_and_password_register_capture_valid_timezone_and_recovery_cascades_alert()
    {
        // Setup with valid timezone
        var setupRes = await f.Host.Scenario(s =>
        {
            s.Post.Json(new SetupOrg(MeshsteadFixture.SetupToken, "Timezone Org", "Admin", "Europe/London")).ToUrl("/api/setup");
            s.StatusCodeShouldBe(201);
        });
        var setup = (await setupRes.ReadAsJsonAsync<SetupCompleted>()).ShouldNotBeNull();

        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var admin = (await q.LoadAsync<Person>(setup.PersonId)).ShouldNotBeNull();
            admin.TimeZone.ShouldBe("Europe/London");
        }

        // Add a member and register via password with valid timezone
        var invited = await f.AddPersonAsync(setup.PersonId, "Bob");
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new CompletePasswordRegistration(invited.InviteCode, "bob", "correct horse battery", "America/Los_Angeles"))
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });

        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var bob = (await q.LoadAsync<Person>(invited.PersonId)).ShouldNotBeNull();
            bob.TimeZone.ShouldBe("America/Los_Angeles");
        }

        // Issue a recovery invite for Bob and complete password registration -> cascades RecoveryCompleted
        var (recoveryInvite, recoveryCode) = Invite.Issue(invited.PersonId, DateTimeOffset.UtcNow, isRecovery: true);
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(recoveryInvite);
            await session.SaveChangesAsync();
        }

        var tracked = await f.Host.TrackActivity()
            .Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
                s.Post.Json(new CompletePasswordRegistration(recoveryCode, null, "new correct horse battery", "Invalid/Zone"))
                    .ToUrl("/api/auth/password/register");
                s.StatusCodeShouldBe(204);
            })));

        var sent = tracked.Sent.MessagesOf<NotifySecurityEvent>().ToList();
        sent.ShouldContain(m => m.PersonId == invited.PersonId && m.Kind == SecurityAlertKind.RecoveryCompleted);

        // Invalid timezone should not overwrite Bob's valid timezone
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var bob = (await q.LoadAsync<Person>(invited.PersonId)).ShouldNotBeNull();
            bob.TimeZone.ShouldBe("America/Los_Angeles");
        }
    }

    [Fact]
    public async Task admin_can_set_and_clear_org_skill_review_model_with_validation_and_audit()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var member = await f.AddPersonAsync(setup.PersonId, "Member");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Put.Json(new SkillReviewModelRequest("echo", "echo-1")).ToUrl("/api/admin/skill-review-model");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new SkillReviewModelRequest("echo", "")).ToUrl("/api/admin/skill-review-model");
            s.StatusCodeShouldBe(400);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new SkillReviewModelRequest("no-such-provider", "m1")).ToUrl("/api/admin/skill-review-model");
            s.StatusCodeShouldBe(400);
        });

        var setRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new SkillReviewModelRequest("echo", "echo-1")).ToUrl("/api/admin/skill-review-model");
            s.StatusCodeShouldBe(200);
        });
        var setView = (await setRes.ReadAsJsonAsync<SkillReviewModelView>()).ShouldNotBeNull();
        setView.SkillReviewModel.ShouldBe(new ProviderChoice("echo", "echo-1"));

        var orgRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/org");
            s.StatusCodeShouldBe(200);
        });
        var orgView = (await orgRes.ReadAsJsonAsync<OrgSettingsView>()).ShouldNotBeNull();
        orgView.SkillReviewModel.ShouldBe(new ProviderChoice("echo", "echo-1"));

        var clearRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new SkillReviewModelRequest(null, null)).ToUrl("/api/admin/skill-review-model");
            s.StatusCodeShouldBe(200);
        });
        var clearView = (await clearRes.ReadAsJsonAsync<SkillReviewModelView>()).ShouldNotBeNull();
        clearView.SkillReviewModel.ShouldBeNull();

        await using var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var audits = await q.Query<OrgAudit>()
            .Where(a => a.OrgId == orgView.Id && a.Kind == OrgAuditKind.SkillReviewModelUpdated)
            .ToListAsync();
        audits.Count.ShouldBe(2);
    }
}
