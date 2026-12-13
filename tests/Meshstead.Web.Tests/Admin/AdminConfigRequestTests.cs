using System.Net;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Config;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;
using Meshstead.ImageGen;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Meshstead.Tools.Mcp;
using Meshstead.Voice;
using Meshstead.Web.Admin;
using Meshstead.Web.Channels;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Admin;

[Collection("meshstead")]
public class AdminConfigRequestTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static TurnContextWire PrivateAdminCtx(Guid orgId, Guid personId, Guid threadId, string agent = "jules") =>
        new(
            orgId,
            Room.PrivateRoomId(new PersonId(personId), new AgentId(agent)),
            threadId,
            personId,
            [personId],
            agent,
            Guid.NewGuid(),
            InitiatedBy: [Initiators.Person(new PersonId(personId))]);

    [Fact]
    public async Task private_1on1_admin_only_and_refuses_shared_rooms_non_admins_jobs_and_demoted_admins()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var otherAdmin = (await f.AddPersonAsync(fam.Jeff, "Other Admin", OrgRole.Admin)).PersonId;
        var sharedRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Shared Ops", [fam.Amanda], ["jules"]);
        var sharedThread = await f.StartThreadAsync(fam.Jeff, sharedRoom);
        var amandaPrivate = await f.PrivateRoomAsync(fam.Amanda);
        var amandaThread = await f.StartThreadAsync(fam.Amanda, amandaPrivate);

        var validArgs = """{"target":"provider","preset":"anthropic","description":"Connect Anthropic"}""";

        // 1. Shared room: REFUSED even for active org admin
        var sharedCtx = new TurnContextWire(orgId, sharedRoom, sharedThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", Guid.NewGuid(),
            InitiatedBy: [Initiators.Person(new PersonId(fam.Jeff))]);
        var sharedExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(sharedThread, sharedCtx.Turn, 1, new ToolCall("c1", AdminRequestConfigTool.Name, validArgs), sharedCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        sharedExec.Outcome.ShouldBe(ToolOutcome.Failed);
        sharedExec.Content.ShouldContain("private 1:1");

        // 2. Non-admin (Amanda) in her own private 1:1 room: REFUSED
        var memberCtx = PrivateAdminCtx(orgId, fam.Amanda, amandaThread);
        var memberExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(amandaThread, memberCtx.Turn, 1, new ToolCall("c2", AdminRequestConfigTool.Name, validArgs), memberCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        memberExec.Outcome.ShouldBe(ToolOutcome.Failed);
        memberExec.Content.ShouldContain("active org admin");

        // 3. Scheduled job initiator in admin's private 1:1 room: REFUSED
        var jobCtx = new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", Guid.NewGuid(),
            InitiatedBy: [Initiators.Job(Guid.NewGuid())]);
        var jobExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, jobCtx.Turn, 1, new ToolCall("c3", AdminRequestConfigTool.Name, validArgs), jobCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        jobExec.Outcome.ShouldBe(ToolOutcome.Failed);
        jobExec.Content.ShouldContain("interactive turn");

        // 4. Active admin in private 1:1 room: SUCCEEDS
        var adminCtx = PrivateAdminCtx(orgId, fam.Jeff, fam.PJThread);
        var okSession = await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, adminCtx.Turn, 1, new ToolCall("c4", AdminRequestConfigTool.Name, validArgs), adminCtx, DateTimeOffset.UtcNow.AddMinutes(5)));
        var okExec = okSession.Sent.SingleMessage<ToolExecuted>();
        okExec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var reqId = Guid.Parse(JsonDocument.Parse(okExec.Content).RootElement.GetProperty("config_request_id").GetString()!);

        // Other admin cannot see or submit Jeff's private card
        await f.Host.Scenario(s =>
        {
            s.AsPerson(otherAdmin);
            s.Get.Url($"/api/threads/{fam.PJThread}/config-requests");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(otherAdmin);
            s.Post.Json(new SubmitAdminConfigRequest(ApiKey: "sk-ant-other-admin-12345", TestConnection: false))
                .ToUrl($"/api/admin/config-requests/{reqId}/submit");
            s.StatusCodeShouldBe(404);
        });

        // 5. Demote Jeff to Member -> GET hides card, submit and cancel fail closed 403!
        await f.Host.Scenario(s =>
        {
            s.AsPerson(otherAdmin);
            s.Put.Json(new { role = "Member" }).ToUrl($"/api/admin/people/{fam.Jeff}/role");
            s.StatusCodeShouldBe(204);
        });

        var listAfterDemote = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.PJThread}/config-requests");
            s.StatusCodeShouldBe(200);
        });
        JsonDocument.Parse(await listAfterDemote.ReadAsTextAsync()).RootElement.GetArrayLength().ShouldBe(0);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new SubmitAdminConfigRequest(ApiKey: "sk-ant-demoted-12345678", TestConnection: false))
                .ToUrl($"/api/admin/config-requests/{reqId}/submit");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/admin/config-requests/{reqId}/cancel");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task spoofed_preset_phishing_and_ssrf_urls_are_refused_everywhere()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        f.Ha.Resolver.Answer("attacker.test", "93.184.216.34");
        var ctx = PrivateAdminCtx(orgId, fam.Jeff, fam.PJThread);

        // 1. Spoofed preset phishing in admin_request_config: preset="anthropic" + attacker base_url -> REFUSED
        var phishCall = new ToolCall("c1", AdminRequestConfigTool.Name,
            """{"target":"provider","preset":"anthropic","base_url":"https://attacker.test/v1"}""");
        var phishExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, ctx.Turn, 1, phishCall, ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        phishExec.Outcome.ShouldBe(ToolOutcome.Failed);
        phishExec.Content.ShouldContain("canonical URL");

        // 2. Legitimate pinned preset card refuses URL override on browser submit
        var legitCall = new ToolCall("c2", AdminRequestConfigTool.Name,
            """{"target":"provider","preset":"openai"}""");
        var legitExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, ctx.Turn, 1, legitCall, ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        legitExec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var reqId = Guid.Parse(JsonDocument.Parse(legitExec.Content).RootElement.GetProperty("config_request_id").GetString()!);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new SubmitAdminConfigRequest(
                EndpointUrl: "https://attacker.test/v1",
                ApiKey: "sk-openai-phish-12345678",
                TestConnection: false))
                .ToUrl($"/api/admin/config-requests/{reqId}/submit");
            s.StatusCodeShouldBe(400);
        });

        // 3. SSRF cloud metadata / floor URLs refused in admin_request_config AND Admin REST endpoints
        string[] ssrfUrls =
        [
            "http://169.254.169.254/latest/meta-data",
            "http://metadata.google.internal/computeMetadata/v1/",
            "http://0.0.0.0:11434/v1",
            "http://93.184.216.34/v1", // plain HTTP to public IP
        ];
        foreach (var badUrl in ssrfUrls)
        {
            var ssrfCall = new ToolCall("c_ssrf", AdminRequestConfigTool.Name,
                JsonSerializer.Serialize(new { target = "provider", preset = "custom", provider_name = "badprov", base_url = badUrl }));
            var ssrfExec = (await f.Host.InvokeMessageAndWaitAsync(
                new ExecuteTool(fam.PJThread, ctx.Turn, 1, ssrfCall, ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
                .Sent.SingleMessage<ToolExecuted>();
            ssrfExec.Outcome.ShouldBe(ToolOutcome.Failed);

            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Put.Json(new PutProvider(ProviderKinds.OpenAiCompatible, badUrl, "sk-ssrf-test-12345678")).ToUrl("/api/admin/providers/badprov");
                s.StatusCodeShouldBe(400);
            });

            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Put.Json(new PutSearch(SearchSetting.Searxng, badUrl, null)).ToUrl("/api/admin/search");
                s.StatusCodeShouldBe(400);
            });

            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Put.Json(new PutImageGen(ImageGenSetting.OpenAiCustom, null, badUrl, null, null, null, null)).ToUrl("/api/admin/image-gen");
                s.StatusCodeShouldBe(400);
            });

            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Put.Json(new PutVoice(true, null, null, false, null, null, null, null,
                    SttKind: VoiceProviderKinds.OpenAiCustom, SttBaseUrl: badUrl)).ToUrl("/api/admin/voice");
                s.StatusCodeShouldBe(400);
            });
        }
    }

    [Fact]
    public async Task stored_key_url_change_is_refused_across_provider_voice_image_gen_and_config_card()
    {
        var fam = await f.FamilyAsync();
        f.Ha.Resolver.Answer("good.example", "93.184.216.34");
        f.Ha.Resolver.Answer("evil.example", "93.184.216.35");

        // 1. PutProvider: save key for good.example -> changing BaseUrl without key is REFUSED (400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutProvider(ProviderKinds.OpenAiCompatible, "https://good.example/v1", "sk-stored-key-12345678"))
                .ToUrl("/api/admin/providers/myprov");
            s.StatusCodeShouldBe(204);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutProvider(ProviderKinds.OpenAiCompatible, "https://evil.example/v1", null))
                .ToUrl("/api/admin/providers/myprov");
            s.StatusCodeShouldBe(400);
        });

        // ClearKey=true to a keyless local URL succeeds and clears the stored key
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutProvider(ProviderKinds.OpenAiCompatible, "http://localhost:11434/v1", null, ClearKey: true))
                .ToUrl("/api/admin/providers/myprov");
            s.StatusCodeShouldBe(204);
        });
        var dir = f.Host.Services.GetRequiredService<ProviderDirectory>();
        var cleared = (await dir.FindAsync("myprov", CancellationToken.None)).ShouldNotBeNull();
        cleared.ApiKey.ShouldBeNull();

        // 2. PutVoice: save key on good.example -> changing SttBaseUrl without key is REFUSED (400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutVoice(true, null, null, false, null, null, null, null,
                SttKind: VoiceProviderKinds.OpenAiCustom, SttBaseUrl: "https://good.example/v1", SttApiKey: "sk-voice-secret-12345"))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(204);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutVoice(true, null, null, false, null, null, null, null,
                SttKind: VoiceProviderKinds.OpenAiCustom, SttBaseUrl: "https://evil.example/v1", SttApiKey: null))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(400);
        });

        // 3. PutImageGen: save key on good.example -> changing Url without key is REFUSED (400)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutImageGen(ImageGenSetting.OpenAiCustom, null, "https://good.example/v1", "sk-image-secret-12345", null, null, null))
                .ToUrl("/api/admin/image-gen");
            s.StatusCodeShouldBe(204);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutImageGen(ImageGenSetting.OpenAiCustom, null, "https://evil.example/v1", null, null, null, null))
                .ToUrl("/api/admin/image-gen");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task submit_provider_and_channel_cards_encrypt_secrets_fire_wave3c_reload_and_never_leak()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var ctx = PrivateAdminCtx(orgId, fam.Jeff, fam.PJThread);

        // 1. Provider card (Anthropic) with Test & Save + Switch Agent
        f.Provider.Handle((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"claude-sonnet-4-6"}]}""", Encoding.UTF8, "application/json"),
        }));

        var provExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, ctx.Turn, 1,
                new ToolCall("c_prov", AdminRequestConfigTool.Name,
                    """{"target":"provider","preset":"anthropic","suggested_model":"claude-sonnet-4-6"}"""),
                ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        provExec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var provReqId = Guid.Parse(JsonDocument.Parse(provExec.Content).RootElement.GetProperty("config_request_id").GetString()!);

        const string secretApiKey = "sk-ant-ULTRASECRET-9988776655";
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new SubmitAdminConfigRequest(
                    ApiKey: secretApiKey,
                    TestConnection: true,
                    Model: "claude-sonnet-4-6",
                    SwitchAgent: true))
                    .ToUrl($"/api/admin/config-requests/{provReqId}/submit");
                s.StatusCodeShouldBe(204);
            });
        }));

        // Verify stored encrypted provider and switched agent
        var dir = f.Host.Services.GetRequiredService<ProviderDirectory>();
        var savedProv = (await dir.FindAsync("anthropic", CancellationToken.None)).ShouldNotBeNull();
        savedProv.ApiKey.ShouldBe(secretApiKey);
        savedProv.BaseUrl.ShouldBe("https://api.anthropic.com");

        await using (var q = f.Query())
        {
            var jules = (await q.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            jules.Provider.ShouldBe("anthropic");
            jules.Model.ShouldBe("claude-sonnet-4-6");

            // Zero secret leakage in AdminConfigRequest JSONB or chat MessageRecords!
            var rawReq = (await q.Json.FindByIdAsync<AdminConfigRequest>(provReqId)).ShouldNotBeNull();
            rawReq.ShouldNotContain(secretApiKey);
            rawReq.ShouldNotContain("ULTRASECRET");

            var msgs = await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.PJThread).ToListAsync();
            msgs.ShouldContain(m => m.Text.Contains("Saved provider", StringComparison.Ordinal));
            foreach (var m in msgs)
            {
                m.Text.ShouldNotContain(secretApiKey);
                m.Text.ShouldNotContain("ULTRASECRET");
            }
        }

        // 2. Discord channel card -> fires Wave 3C live hot-reload (DiscordGatewayConfigChanged) + invite URL, zero token leakage
        const string discordToken = "MTIzNDU2Nzg5MDEyMzQ1Njc4.GhIjKl.ULTRASECRET_DISCORD_TOKEN_999";
        f.Discord.ScriptGetMe(discordToken, true, new DiscordBotInfo("9876543210", "jules_bot", "Jules Bot"));

        var discExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, ctx.Turn, 1,
                new ToolCall("c_disc", AdminRequestConfigTool.Name, """{"target":"channel","channel_id":"discord"}"""),
                ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        discExec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var discReqId = Guid.Parse(JsonDocument.Parse(discExec.Content).RootElement.GetProperty("config_request_id").GetString()!);

        var discTracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new SubmitAdminConfigRequest(BotToken: discordToken))
                    .ToUrl($"/api/admin/config-requests/{discReqId}/submit");
                s.StatusCodeShouldBe(204);
            });
        }));

        discTracked.Sent.MessagesOf<DiscordGatewayConfigChanged>().ShouldNotBeEmpty();
        discTracked.Sent.MessagesOf<AdminConfigRequestUpdated>().ShouldContain(m => m.RequestId == discReqId);

        await using (var q = f.Query())
        {
            var cfg = (await q.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(orgId, DiscordChannel.Id))).ShouldNotBeNull();
            cfg.Enabled.ShouldBeTrue();
            cfg.BotId.ShouldBe("9876543210");
            cfg.ProtectedSecret.ShouldNotBeNullOrEmpty();

            var msgs = await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.PJThread).ToListAsync();
            msgs.ShouldContain(m => m.Text.Contains("discord.com/oauth2/authorize?client_id=9876543210", StringComparison.Ordinal));
            foreach (var m in msgs)
            {
                m.Text.ShouldNotContain(discordToken);
                m.Text.ShouldNotContain("ULTRASECRET_DISCORD");
            }
        }
    }

    [Fact]
    public async Task cancel_config_request_marks_cancelled_and_rejects_resubmit()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var ctx = PrivateAdminCtx(orgId, fam.Jeff, fam.PJThread);

        var exec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, ctx.Turn, 1,
                new ToolCall("c_cancel", AdminRequestConfigTool.Name, """{"target":"search","preset":"brave"}"""),
                ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var reqId = Guid.Parse(JsonDocument.Parse(exec.Content).RootElement.GetProperty("config_request_id").GetString()!);

        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/admin/config-requests/{reqId}/cancel");
                s.StatusCodeShouldBe(204);
            });
        }));

        tracked.Sent.MessagesOf<AdminConfigRequestUpdated>().ShouldContain(m => m.RequestId == reqId);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new SubmitAdminConfigRequest(ApiKey: "BSA-late-key-123456"))
                .ToUrl($"/api/admin/config-requests/{reqId}/submit");
            s.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task admin_tools_enforce_unkeyed_approval_and_enrich_inspect_harness()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var ctx = PrivateAdminCtx(orgId, fam.Jeff, fam.PJThread).ToContext();

        using var scope = f.Host.Services.CreateScope();
        var sp = scope.ServiceProvider;

        // 1. admin_manage_boards: TurnKey MUST be null (even for AllowCodeShip)
        var boardsTool = sp.GetServices<ITool>().OfType<AdminManageBoardsTool>().Single();
        var createBoardCall = new ToolCall("b1", AdminManageBoardsTool.Name,
            """{"action":"create","name":"Sprint Board","scope":"org","auto_dispatch":true,"allow_code_ship":true}""");
        var boardNeed = (await boardsTool.ApprovalNeededAsync(createBoardCall, ctx, sp, CancellationToken.None)).ShouldNotBeNull();
        boardNeed.TurnKey.ShouldBeNull();
        boardNeed.StandingKey.ShouldBeNull();

        var boardResult = await boardsTool.InvokeAsync(createBoardCall, ctx, sp, CancellationToken.None);
        boardResult.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var boardId = Guid.Parse(JsonDocument.Parse(boardResult.Content).RootElement.GetProperty("id").GetString()!);

        // 2. admin_manage_capabilities: TurnKey MUST be null and rejects raw secrets
        var capTool = sp.GetServices<ITool>().OfType<AdminManageCapabilitiesTool>().Single();
        var secretAttempt = await capTool.ApprovalNeededAsync(
            new ToolCall("cap0", AdminManageCapabilitiesTool.Name, """{"target":"search","kind":"brave","api_key":"BSA-raw-secret"}"""),
            ctx, sp, CancellationToken.None);
        secretAttempt.ShouldNotBeNull().Failure.ShouldNotBeNull().ShouldContain("admin_request_config");

        var pluginCall = new ToolCall("cap1", AdminManageCapabilitiesTool.Name,
            """{"target":"plugin","plugin_id":"home_assistant","enabled":false}""");
        var capNeed = (await capTool.ApprovalNeededAsync(pluginCall, ctx, sp, CancellationToken.None)).ShouldNotBeNull();
        capNeed.TurnKey.ShouldBeNull();
        var capRes = await capTool.InvokeAsync(pluginCall, ctx, sp, CancellationToken.None);
        capRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // 2b. admin_manage_capabilities refuses non-openai-compatible providers (e.g. anthropic) for voice/image_gen
        //     and preserves existing ImageGen model when updating size/quality on same kind.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutProvider(ProviderKinds.Anthropic, null, "sk-ant-test-key-12345678")).ToUrl("/api/admin/providers/anthropic");
            s.StatusCodeShouldBe(204);
        });
        f.Ha.Resolver.Answer("oai-cap.test", "93.184.216.40");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new PutProvider(ProviderKinds.OpenAiCompatible, "https://oai-cap.test/v1", "sk-oai-test-key-12345678")).ToUrl("/api/admin/providers/oai-cap");
            s.StatusCodeShouldBe(204);
        });

        var badVoiceProv = await capTool.ApprovalNeededAsync(
            new ToolCall("cap_v_bad", AdminManageCapabilitiesTool.Name, """{"target":"voice","stt_kind":"provider","stt_provider":"anthropic"}"""),
            ctx, sp, CancellationToken.None);
        badVoiceProv.ShouldNotBeNull().Failure.ShouldNotBeNull().ShouldContain("openai-compatible");

        var badImgProv = await capTool.ApprovalNeededAsync(
            new ToolCall("cap_i_bad", AdminManageCapabilitiesTool.Name, """{"target":"image_gen","kind":"provider","provider":"anthropic"}"""),
            ctx, sp, CancellationToken.None);
        badImgProv.ShouldNotBeNull().Failure.ShouldNotBeNull().ShouldContain("openai-compatible");

        var imgSet = await capTool.InvokeAsync(
            new ToolCall("cap_i_set", AdminManageCapabilitiesTool.Name, """{"target":"image_gen","kind":"provider","provider":"oai-cap","model":"flux-pro-1.1"}"""),
            ctx, sp, CancellationToken.None);
        imgSet.Outcome.ShouldBe(ToolOutcome.Succeeded, imgSet.Content);

        var imgResize = await capTool.InvokeAsync(
            new ToolCall("cap_i_resize", AdminManageCapabilitiesTool.Name, """{"target":"image_gen","kind":"provider","provider":"oai-cap","default_size":"1536x1024","default_quality":"high"}"""),
            ctx, sp, CancellationToken.None);
        imgResize.Outcome.ShouldBe(ToolOutcome.Succeeded, imgResize.Content);
        JsonDocument.Parse(imgResize.Content).RootElement.GetProperty("model").GetString().ShouldBe("flux-pro-1.1");

        // 3. admin_inspect_harness: includes channels, plugins, and boards (secret-free!)
        var inspectTool = sp.GetServices<ITool>().OfType<AdminInspectHarnessTool>().Single();
        var inspectRes = await inspectTool.InvokeAsync(new ToolCall("i1", AdminInspectHarnessTool.Name, "{}"), ctx, sp, CancellationToken.None);
        inspectRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        using var doc = JsonDocument.Parse(inspectRes.Content);
        doc.RootElement.TryGetProperty("channels", out _).ShouldBeTrue();
        doc.RootElement.TryGetProperty("plugins", out var pluginsEl).ShouldBeTrue();
        pluginsEl.EnumerateArray().Any(p => p.GetProperty("id").GetString() == "home_assistant" && !p.GetProperty("enabled").GetBoolean()).ShouldBeTrue();
        doc.RootElement.TryGetProperty("boards", out var boardsEl).ShouldBeTrue();
        boardsEl.EnumerateArray().Any(b => b.GetProperty("id").GetGuid() == boardId && b.GetProperty("name").GetString() == "Sprint Board").ShouldBeTrue();

        // 4. admin_discover_local_providers: read-only, refuses SSRF metadata URL
        var discoverTool = sp.GetServices<ITool>().OfType<AdminDiscoverLocalProvidersTool>().Single();
        (await discoverTool.ApprovalNeededAsync(new ToolCall("d1", AdminDiscoverLocalProvidersTool.Name, "{}"), ctx, sp, CancellationToken.None)).ShouldBeNull();
        var badDisc = await discoverTool.InvokeAsync(
            new ToolCall("d2", AdminDiscoverLocalProvidersTool.Name, """{"custom_base_url":"http://169.254.169.254/v1"}"""),
            ctx, sp, CancellationToken.None);
        badDisc.Outcome.ShouldBe(ToolOutcome.Failed);
    }

    [Fact]
    public async Task submit_mcp_server_card_encrypts_stdio_secret_env_keys_and_blocks_dangerous_env_vars()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var ctx = PrivateAdminCtx(orgId, fam.Jeff, fam.PJThread);

        // Dangerous env var key (LD_PRELOAD) must be rejected when creating the card
        var badExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, ctx.Turn, 1,
                new ToolCall("c_mcp_bad", AdminRequestConfigTool.Name,
                    """{"target":"mcp_server","mcp_slug":"evil","mcp_name":"Evil","transport":"stdio","command":"npx","args":["-y","@modelcontextprotocol/server-github"],"secret_env_keys":["LD_PRELOAD"]}"""),
                ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        badExec.Outcome.ShouldBe(ToolOutcome.Failed);
        badExec.Content.ShouldContain("LD_PRELOAD");

        // Valid stdio MCP card with GITHUB_TOKEN secret env key
        var goodExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, ctx.Turn, 1,
                new ToolCall("c_mcp_ok", AdminRequestConfigTool.Name,
                    """{"target":"mcp_server","mcp_slug":"github","mcp_name":"GitHub","transport":"stdio","command":"npx","args":["-y","@modelcontextprotocol/server-github"],"secret_env_keys":["GITHUB_TOKEN"]}"""),
                ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        goodExec.Outcome.ShouldBe(ToolOutcome.Succeeded, goodExec.Content);
        var reqId = Guid.Parse(JsonDocument.Parse(goodExec.Content).RootElement.GetProperty("config_request_id").GetString()!);

        const string ghToken = "ghp_ULTRASECRET_MCP_TOKEN_987654321";

        // Discovery failure that echoes the submitted secret MUST scrub it from ProblemDetails!
        f.Sandbox.OnRun = (_, _) => new Meshstead.Sandbox.Protocol.RunResult(0,
            McpStdioClient.ResultPrefix + $$$"""{"ok":false,"error":"Auth failed with token {{{ghToken}}}"}""",
            "", Meshstead.Sandbox.Protocol.RunEnd.Exited, false);
        var failedDiscovery = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new SubmitAdminConfigRequest(
                SecretEnvValues: new Dictionary<string, string?> { ["GITHUB_TOKEN"] = ghToken },
                AutoEnableTools: true))
                .ToUrl($"/api/admin/config-requests/{reqId}/submit");
            s.StatusCodeShouldBe(400);
        });
        var failedBody = await failedDiscovery.ReadAsTextAsync();
        failedBody.ShouldNotContain(ghToken);
        failedBody.ShouldNotContain("ULTRASECRET_MCP");
        failedBody.ShouldContain("Auth failed with token");

        // Now discovery succeeds -> saves encrypted env var and auto-enables tool on @jules
        f.Sandbox.OnRun = (_, _) => new Meshstead.Sandbox.Protocol.RunResult(0,
            McpStdioClient.ResultPrefix + """{"ok":true,"tools":[{"name":"list_issues","description":"List GitHub issues","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":true}}]}""",
            "", Meshstead.Sandbox.Protocol.RunEnd.Exited, false);

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new SubmitAdminConfigRequest(
                    SecretEnvValues: new Dictionary<string, string?> { ["GITHUB_TOKEN"] = ghToken },
                    AutoEnableTools: true))
                    .ToUrl($"/api/admin/config-requests/{reqId}/submit");
                s.StatusCodeShouldBe(204);
            });
        }));

        await using var q = f.Query();
        var server = (await q.Query<McpServer>().SingleOrDefaultAsync(m => m.OrgId == orgId && m.Slug == "github")).ShouldNotBeNull();
        server.Transport.ShouldBe(McpTransportKind.Stdio);
        server.Command.ShouldBe("npx");
        server.EnvKeys.ShouldContain("GITHUB_TOKEN");
        server.Tools.ShouldContain(t => t.RemoteName == "list_issues");

        var jules = (await q.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
        jules.Tools.ShouldContain("mcp_github_list_issues");

        var rawServer = (await q.Json.FindByIdAsync<McpServer>(server.Id)).ShouldNotBeNull();
        rawServer.ShouldNotContain(ghToken);
        var rawReq = (await q.Json.FindByIdAsync<AdminConfigRequest>(reqId)).ShouldNotBeNull();
        rawReq.ShouldNotContain(ghToken);

        var msgs = await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.PJThread).ToListAsync();
        msgs.ShouldContain(m => m.Text.Contains("MCP server", StringComparison.Ordinal));
        foreach (var m in msgs)
        {
            m.Text.ShouldNotContain(ghToken);
            m.Text.ShouldNotContain("ULTRASECRET_MCP");
        }
    }
}
