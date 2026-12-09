using System.Text.Json;
using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Delivery;
using Meshstead.Identity;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Web.Admin;
using Meshstead.Web.Channels;
using Meshstead.Web.Delivery;
using Meshstead.Web.Tests.Api;
using Meshstead.Web.Tests.Delivery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Channels;

[Collection("meshstead")]
public class TelegramChannelTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string BotToken = "123456789:SECRET_TELEGRAM_TOKEN_ABC_0001";
    private const string SecondBotToken = "987654321:SECOND_TELEGRAM_TOKEN_XYZ_9999";

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IChannelInboundSink Sink => f.Host.Services.GetRequiredService<IChannelInboundSink>();

    private async Task ConfigureTelegramAsync(Guid adminId, string token = BotToken, bool enabled = true)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Put.Json(new { enabled, botToken = token }).ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(204);
        });
    }

    private async Task<LinkCodeView> IssueCodeAsync(Guid personId)
    {
        var resp = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Url("/api/me/channels/telegram/link-code");
            s.StatusCodeShouldBe(200);
        });
        return (await resp.ReadAsJsonAsync<LinkCodeView>())!;
    }

    private async Task<ChannelInboundMessage> ReceiveDmAsync(
        string userId,
        string msgId,
        string text,
        string? replyToMsgId = null,
        string? display = "@jeffcj")
    {
        var inbound = new ChannelInboundMessage(
            TelegramChannel.Id,
            userId,
            display,
            userId,
            IsDirectMessage: true,
            msgId,
            replyToMsgId,
            text,
            f.Clock.GetUtcNow());

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ => await Sink.HandleMessageAsync(inbound, CancellationToken.None)));
        return inbound;
    }

    private async Task LinkViaTelegramAsync(Guid personId, string externalUserId, string msgId = "1", string? display = "@jeffcj")
    {
        var code = await IssueCodeAsync(personId);
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(
                TelegramChannel.Id,
                externalUserId,
                display,
                externalUserId,
                IsDirectMessage: true,
                msgId,
                null,
                $"/link {code.Code}",
                f.Clock.GetUtcNow()),
            CancellationToken.None);
    }

    [Fact]
    public async Task admin_telegram_config_crud_validates_live_never_echoes_secret_and_registers_known_secrets()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;

        var initial = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<TelegramAdminView>();
        initial!.Enabled.ShouldBeFalse();
        initial.TokenSet.ShouldBeFalse();

        // Malformed token rejected cleanly
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = "not-a-valid-bot-token" }).ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(400);
        });

        // Failed GetMe verification rejected cleanly
        f.Telegram.ScriptGetMe(SecondBotToken, ok: false, error: "Telegram rejected this bot token.");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = SecondBotToken }).ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(400);
        });

        // Save valid token & verify secret is masked + stored in IKnownSecrets
        await ConfigureTelegramAsync(jeff, BotToken, enabled: true);

        var viewText = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(200);
        })).ReadAsTextAsync();
        viewText.ShouldNotContain(BotToken);

        var view = JsonSerializer.Deserialize<TelegramAdminView>(viewText, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        view.Enabled.ShouldBeTrue();
        view.TokenSet.ShouldBeTrue();
        view.TokenLast4.ShouldBe("0001");
        view.BotHandle.ShouldBe("meshstead_test_bot");

        var secretStore = f.Host.Services.GetRequiredService<ChannelSecretStore>();
        var knownSecrets = await secretStore.ListAsync(CancellationToken.None);
        knownSecrets.ShouldContain(BotToken);

        // Toggle off preserving saved token, then delete cleanly
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = false, botToken = (string?)null }).ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(204);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Delete.Url("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(204);
        });

        var afterDelete = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<TelegramAdminView>();
        afterDelete!.Enabled.ShouldBeFalse();
        afterDelete.TokenSet.ShouldBeFalse();
    }

    [Fact]
    public async Task link_code_redemption_handles_start_link_expiry_reuse_hijack_unlinked_and_unlink()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;
        var amanda = (await f.AddPersonAsync(jeff, "Amanda")).PersonId;
        await ConfigureTelegramAsync(jeff);

        // Unlinked sender gets neutral message with no org/agent details
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "5001", "@stranger", "5001", true, "m1", null, "hi", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent.Count.ShouldBe(1);
        f.Telegram.Sent[0].HtmlText.ShouldContain("not linked");

        // Jeff generates code and redeems via /start <token> deep link
        var code = await IssueCodeAsync(jeff);
        code.Code.Length.ShouldBe(14);
        code.DeepLinkUrl.ShouldStartWith("https://t.me/meshstead_test_bot?start=");
        var token = code.DeepLinkUrl.Split("start=")[1];

        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "m2", null, $"/start {token}", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent[^1].HtmlText.ShouldContain("Linked to Meshstead as Jeff");

        // Reusing same code fails
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7002", "@attacker", "7002", true, "m3", null, $"/link {code.Code}", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent[^1].HtmlText.ShouldContain("invalid or expired");

        // Hijack attempt: Amanda's fresh code cannot overwrite Jeff's already-linked Telegram user 7001
        var amandaCode = await IssueCodeAsync(amanda);
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "m4", null, $"/link {amandaCode.Code}", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent[^1].HtmlText.ShouldContain("already linked to another person");

        // Expired code is rejected
        f.ClockAt(f.Clock.GetUtcNow().AddMinutes(11));
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7002", "@amanda", "7002", true, "m5", null, $"/link {amandaCode.Code}", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent[^1].HtmlText.ShouldContain("invalid or expired");

        // Test channel message & API status + unlink
        var testResp = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Post.Url("/api/me/channels/telegram/test");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<TestChannelResult>();
        testResp!.Sent.ShouldBeTrue();

        var list = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/me/channels");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<List<MyChannelView>>();
        var tg = list!.Single(c => c.ChannelId == TelegramChannel.Id);
        tg.Linked.ShouldBeTrue();
        tg.ExternalDisplay.ShouldBe("@jeffcj");

        // Unlink via slash command
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "m6", null, "/unlink", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent[^1].HtmlText.ShouldContain("Unlinked from Meshstead");

        var afterUnlink = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/me/channels");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<List<MyChannelView>>();
        afterUnlink!.Single(c => c.ChannelId == TelegramChannel.Id).Linked.ShouldBeFalse();
    }

    [Fact]
    public async Task inbound_dm_commands_swipe_reply_dedup_and_active_window_work_end_to_end()
    {
        var fam = await f.FamilyAsync();
        await f.CreateAgentAsync(fam.Jeff, id: "ada", displayName: "Ada", provider: "fake");
        await ConfigureTelegramAsync(fam.Jeff);
        await LinkViaTelegramAsync(fam.Jeff, "7001");
        f.Telegram.Reset();

        // /help and /agents commands
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "c1", null, "/help", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent[^1].HtmlText.ShouldContain("/use &lt;agent&gt;");

        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "c2", null, "/agents", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent[^1].Buttons.ShouldNotBeNull();
        f.Telegram.Sent[^1].Buttons!.ShouldContain(b => b.Label == "Ada" && b.Data == "ag:ada");

        // Switch agent via /use ada
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "c3", null, "/use ada", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent[^1].HtmlText.ShouldContain("Switched to Ada");

        // Send inbound DM -> creates private room + thread with Ada, triggers turn, delivers full reply to Telegram!
        f.Telegram.Reset();
        f.Model.Script(new FakeStep(Text: "Full reply from Ada with exact details."));
        await ReceiveDmAsync("7001", "dm-1", "Hello Ada from Telegram");

        f.Telegram.Typing.ShouldContain(t => t.ChatId == "7001");
        var replyMsg = f.Telegram.Sent.ShouldHaveSingleItem();
        replyMsg.ChatId.ShouldBe("7001");
        replyMsg.HtmlText.ShouldContain("Full reply from Ada with exact details.");
        var botReplyExternalId = replyMsg.MessageId!;

        // Duplicate ExternalMessageId is ignored idempotently
        await ReceiveDmAsync("7001", "dm-1", "Hello Ada from Telegram");
        f.Telegram.Sent.Count.ShouldBe(1);

        // Even while Jeff has that thread open & visible in the Web UI, replying inside the 15m ActiveConversationWindow still delivers to Telegram!
        await using var q = f.Query();
        var acct = await q.LoadAsync<ChannelAccount>(ChannelIds.AccountId(TelegramChannel.Id, "7001"));
        var activeThreadId = acct!.ActiveThreadId!.Value;

        await using var hub = await HubClient.ConnectAsync(f, fam.Jeff);
        await hub.Connection.InvokeAsync("JoinThread", activeThreadId);
        await hub.Connection.InvokeAsync("SetVisibility", true);

        f.Model.Script(new FakeStep(Text: "Delivered even while tab is open."));
        await ReceiveDmAsync("7001", "dm-2", "Second question while tab open");
        f.Telegram.Sent.Count.ShouldBe(2);
        f.Telegram.Sent[^1].HtmlText.ShouldContain("Delivered even while tab is open.");

        // After > 15m past last Telegram inbound, Web tab visible suppresses BOTH WebPush and Telegram
        f.ClockAt(f.Clock.GetUtcNow().AddMinutes(20));
        f.Model.Script(new FakeStep(Text: "Seen in web only."));
        await f.PostAndWaitAsync(fam.Jeff, activeThreadId, "Posted from web browser");
        f.Telegram.Sent.Count.ShouldBe(2);

        // Switch via /new, then swipe-reply to an older shared-room bot message (outbound link) routes directly back into fam.GThread!
        await hub.Connection.InvokeAsync("SetVisibility", false);
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "c4", null, "/new", f.Clock.GetUtcNow()),
            CancellationToken.None);

        // Post a proactive mention in shared room so Telegram receives an outbound notification carrying MessageId -> creates outbound ChannelMessageLink
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@Jeff ping shared room");
        var sharedBotMsg = f.Telegram.Sent[^1];
        sharedBotMsg.HtmlText.ShouldContain("Amanda mentioned you in Family");
        sharedBotMsg.HtmlText.ShouldContain("@Jeff ping shared room");

        // Swipe-to-reply to that shared room Telegram message routes into fam.GThread!
        await ReceiveDmAsync("7001", "dm-swipe-1", "@jules follow up on shared", replyToMsgId: sharedBotMsg.MessageId);
        var sharedMessages = await f.AgentMessagesAsync(fam.GThread);
        sharedMessages.ShouldContain(m => m.Text.Contains("@jules follow up on shared", StringComparison.Ordinal));

        // Swipe-to-reply to the original Ada message still goes to activeThreadId cleanly
        f.Model.Script(new FakeStep(Text: "Ada original thread."));
        await ReceiveDmAsync("7001", "dm-swipe-2", "Follow up with Ada", replyToMsgId: botReplyExternalId);
        var adaMessages = await f.AgentMessagesAsync(activeThreadId);
        adaMessages.ShouldContain(m => m.Text.Contains("Ada original thread.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task delivery_fanout_handles_push_plus_telegram_toggle_off_unreachable_and_retry_isolation()
    {
        var fam = await f.FamilyAsync();
        await ConfigureTelegramAsync(fam.Jeff);
        await LinkViaTelegramAsync(fam.Jeff, "7001");
        f.Telegram.Reset();

        // Register a Web Push device for Jeff as well
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            if (await users.FindByIdAsync(fam.Jeff.ToString()) is null)
                await users.CreateAsync(new MeshsteadUser { Id = fam.Jeff, PersonId = fam.Jeff, UserName = "jeff" }, "correct horse battery");
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                endpoint = "https://fcm.googleapis.com/fcm/send/jeff-phone",
                p256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8",
                auth = "tBHItJI5svbpez7KI4CCXg",
                label = "Jeff Phone",
            }).ToUrl("/api/me/push/devices");
            s.StatusCodeShouldBe(200);
        });

        // 0. Web-originated AgentReply notifies Web Push only and does NOT leak to Telegram
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "web reply stays off telegram");
        f.WebPush.Sent.Count.ShouldBe(1);
        f.Telegram.Sent.Count.ShouldBe(0);

        // 1. Transient failure (429) on Telegram retries cleanly WITHOUT double-ringing Web Push
        f.Telegram.ScriptSequence(
            "7001",
            new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, 429, "Too Many Requests"),
            new ChannelOutboundResult(ChannelSendOutcome.Sent, "9001", 200));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Amanda);
                    s.Post.Json(new { text = "@Jeff ring both channels" }).ToUrl($"/api/threads/{fam.GThread}/messages");
                    s.StatusCodeShouldBe(202);
                });
            }));

        f.WebPush.Sent.Count.ShouldBe(2);
        f.Telegram.Sent.Count.ShouldBe(2);

        // 2. Delivery toggle off suppresses Telegram outbound while Web Push still delivers
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = false }).ToUrl("/api/me/channels/telegram/delivery");
            s.StatusCodeShouldBe(204);
        });
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@Jeff push only now");
        f.WebPush.Sent.Count.ShouldBe(3);
        f.Telegram.Sent.Count.ShouldBe(2);

        // 3. Re-enable delivery, then script 403 Unreachable -> auto-disables DeliveryEnabled on ChannelAccount
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true }).ToUrl("/api/me/channels/telegram/delivery");
            s.StatusCodeShouldBe(204);
        });
        f.Telegram.ScriptResult("7001", new ChannelOutboundResult(ChannelSendOutcome.Unreachable, null, 403, "Forbidden: blocked"));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@Jeff user blocked bot");

        await using var q = f.Query();
        var acct = await q.LoadAsync<ChannelAccount>(ChannelIds.AccountId(TelegramChannel.Id, "7001"));
        acct!.DeliveryEnabled.ShouldBeFalse();
    }

    [Fact]
    public async Task telegram_approval_buttons_grant_deny_and_guard_wrong_or_expired_callbacks()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;
        var amanda = (await f.AddPersonAsync(jeff, "Amanda")).PersonId;
        await f.CreateAgentAsync(jeff, provider: "fake", tools: ["danger_tool"]);
        var room = await f.PrivateRoomAsync(jeff, "jules");
        var thread = await f.StartThreadAsync(jeff, room);

        await ConfigureTelegramAsync(jeff);
        await LinkViaTelegramAsync(jeff, "7001", msgId: "10", display: "@jeffcj");
        await LinkViaTelegramAsync(amanda, "7002", msgId: "11", display: "@amanda");
        f.Telegram.Reset();

        // Trigger approval card -> Telegram receives message with Approve + Deny inline buttons
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c-tg-1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(jeff, thread, "run danger tool");

        var approvalMsg = f.Telegram.Sent.ShouldHaveSingleItem();
        approvalMsg.Buttons.ShouldNotBeNull();
        approvalMsg.Buttons!.Select(b => b.Label).ShouldBe(["Approve", "Deny"]);
        var approveData = approvalMsg.Buttons[0].Data;

        // Wrong person (Amanda) cannot press Jeff's button
        await Sink.HandleActionAsync(
            new ChannelInboundAction(TelegramChannel.Id, "cb-wrong", "7002", "7002", approvalMsg.MessageId, approveData, f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Callbacks.Last().Text.ShouldBe("Approval not found.");
        f.Telegram.Edited.ShouldBeEmpty();

        // Jeff presses Approve -> grants approval, edits Telegram message clearing buttons, resumes turn to completion!
        f.Model.Script(new FakeStep(Text: "Danger tool finished cleanly."));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await Sink.HandleActionAsync(
                    new ChannelInboundAction(TelegramChannel.Id, "cb-ok", "7001", "7001", approvalMsg.MessageId, approveData, f.Clock.GetUtcNow()),
                    CancellationToken.None);
            }));

        f.Telegram.Callbacks.Last().Text.ShouldBe("Approved");
        var editedApprove = f.Telegram.Edited.ShouldHaveSingleItem();
        editedApprove.ClearButtons.ShouldBeTrue();
        editedApprove.HtmlText.ShouldContain("Approved");
        (await f.AgentMessagesAsync(thread)).ShouldContain(m => m.Text.Contains("Danger tool finished cleanly.", StringComparison.Ordinal));

        // Second card -> Jeff presses Deny -> declines, edits Telegram message clearing buttons
        f.Telegram.Reset();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c-tg-2", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(jeff, thread, "run second danger tool");

        var denyMsg = f.Telegram.Sent.ShouldHaveSingleItem();
        var denyData = denyMsg.Buttons![1].Data;

        f.Model.Script(new FakeStep(Text: "Cancelled as requested."));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await Sink.HandleActionAsync(
                    new ChannelInboundAction(TelegramChannel.Id, "cb-deny", "7001", "7001", denyMsg.MessageId, denyData, f.Clock.GetUtcNow()),
                    CancellationToken.None);
            }));

        f.Telegram.Callbacks.Last().Text.ShouldBe("Denied");
        f.Telegram.Edited.ShouldHaveSingleItem().HtmlText.ShouldContain("Denied");

        // Third card -> expires before button click -> reports Expired cleanly
        f.Telegram.Reset();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c-tg-3", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(jeff, thread, "run expiring danger tool");
        var expMsg = f.Telegram.Sent.ShouldHaveSingleItem();
        var expApproveData = expMsg.Buttons![0].Data;

        f.ClockAt(f.Clock.GetUtcNow().AddHours(25));
        await Sink.HandleActionAsync(
            new ChannelInboundAction(TelegramChannel.Id, "cb-exp", "7001", "7001", expMsg.MessageId, expApproveData, f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Callbacks.Last().Text.ShouldBe("Expired or unavailable");
        f.Telegram.Edited.ShouldHaveSingleItem().HtmlText.ShouldContain("Expired");
    }

    [Fact]
    public async Task onboarding_switchers_rooms_mentions_status_stop_topics_streaming_and_agent_bots_work_end_to_end()
    {
        var fam = await f.FamilyAsync();
        await f.CreateAgentAsync(fam.Jeff, id: "ada", displayName: "Ada", provider: "fake", tools: ["danger_tool"]);

        // Configure org bot with Threaded Mode enabled (has_topics_enabled = true)
        f.Telegram.ScriptGetMe(BotToken, ok: true, new TelegramBotInfo("999000111", "meshstead_test_bot", "Meshstead Bot", HasTopicsEnabled: true));
        await ConfigureTelegramAsync(fam.Jeff, BotToken, enabled: true);

        // Link Jeff -> since org has >1 agents (Jules + Ada), welcome message offers tappable inline buttons!
        var code = await IssueCodeAsync(fam.Jeff);
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "link-1", null, $"/start {code.Code.Replace("-", "")}", f.Clock.GetUtcNow()),
            CancellationToken.None);
        var welcome = f.Telegram.Sent.Last();
        welcome.Buttons.ShouldNotBeNull();
        welcome.Buttons!.Select(b => b.Data).ShouldContain("ag:ada");
        welcome.Buttons!.Select(b => b.Data).ShouldContain("ag:jules");

        // Tapping [Ada] button switches active agent cleanly
        await Sink.HandleActionAsync(
            new ChannelInboundAction(TelegramChannel.Id, "cb-ag", "7001", "7001", welcome.MessageId, "ag:ada", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Callbacks.Last().Text.ShouldBe("Switched to Ada");
        f.Telegram.Edited.Last().HtmlText.ShouldContain("Talking to Ada");

        // /status shows Ada + Switch/New buttons
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "st-1", null, "/status", f.Clock.GetUtcNow()),
            CancellationToken.None);
        var statusMsg = f.Telegram.Sent.Last();
        statusMsg.HtmlText.ShouldContain("Ada");
        statusMsg.Buttons!.Select(b => b.Data).ShouldBe(["cmd:agents", "cmd:new"]);

        // Test PUT /api/me/channels/telegram/default-agent -> switch to Jules, verify GET /api/me/channels reflects it
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { agentId = "jules" }).ToUrl("/api/me/channels/telegram/default-agent");
            s.StatusCodeShouldBe(204);
        });
        var channelsList = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/channels");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<List<MyChannelView>>();
        var tgView = channelsList!.Single(c => c.ChannelId == TelegramChannel.Id);
        tgView.ThreadedMode.ShouldBeTrue();
        tgView.ActiveAgentId.ShouldBe("jules");

        // Smart @ada routing in flat DM switches straight to Ada AND streams via sendMessageDraft AND auto-creates topic on outbound!
        f.Telegram.Reset();
        f.Model.Script(new FakeStep(Text: "**Ada report:** everything looks great."));
        await ReceiveDmAsync("7001", "dm-mention-1", "@ada check status");

        // Streaming draft sent during turn
        f.Telegram.Drafts.ShouldContain(d => d.ChatId == "7001" && d.Text.Contains("Ada report"));
        // Topic auto-created for Ada and outbound reply delivered cleanly into that topic (omitting redundant header/url)
        var adaTopic = f.Telegram.CreatedTopics.ShouldHaveSingleItem();
        adaTopic.Name.ShouldBe("Ada");
        var adaReply = f.Telegram.Sent.ShouldHaveSingleItem();
        adaReply.MessageThreadId.ShouldBe(adaTopic.MessageThreadId);
        adaReply.HtmlText.ShouldBe("<b>Ada report:</b> everything looks great.");
        adaReply.HtmlText.ShouldNotContain("Open in Meshstead");

        // Inbound inside that topic routes back to Ada's topic thread even if org default switches to Jules!
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { agentId = "jules" }).ToUrl("/api/me/channels/telegram/default-agent");
            s.StatusCodeShouldBe(204);
        });
        f.Model.Script(new FakeStep(Text: "Still in Ada topic."));
        var insideTopic = new ChannelInboundMessage(
            TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "dm-topic-1", null, "follow up inside topic", f.Clock.GetUtcNow(),
            ExternalThreadId: adaTopic.MessageThreadId);
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ => await Sink.HandleMessageAsync(insideTopic, CancellationToken.None)));
        f.Telegram.Sent.Last().MessageThreadId.ShouldBe(adaTopic.MessageThreadId);
        f.Telegram.Sent.Last().HtmlText.ShouldContain("Still in Ada topic.");

        // /stop cancels a parked turn awaiting approval inside Ada's topic!
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c-stop-1", "danger_tool", "{}")]));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                await Sink.HandleMessageAsync(insideTopic with { ExternalMessageId = "dm-topic-2", Text = "run danger tool" }, CancellationToken.None)));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                await Sink.HandleMessageAsync(insideTopic with { ExternalMessageId = "dm-topic-stop", Text = "/stop" }, CancellationToken.None)));
        f.Telegram.Sent.Last().HtmlText.ShouldContain("Stopped the active turn");

        // /rooms + tapping [Family] switches active room to shared room!
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "rm-cmd", null, "/rooms", f.Clock.GetUtcNow()),
            CancellationToken.None);
        var roomsPicker = f.Telegram.Sent.Last();
        var famBtn = roomsPicker.Buttons!.Single(b => b.Label.Contains("Family"));
        await Sink.HandleActionAsync(
            new ChannelInboundAction(TelegramChannel.Id, "cb-rm", "7001", "7001", roomsPicker.MessageId, famBtn.Data, f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Callbacks.Last().Text!.ShouldContain("Switched to Family");

        // Replying directly to that unlinked bot confirmation message still routes cleanly into the Family shared room!
        f.Telegram.Reset();
        await ReceiveDmAsync("7001", "dm-after-rm", "@jules hello shared", replyToMsgId: roomsPicker.MessageId);
        f.Telegram.Sent.Last().HtmlText.ShouldContain("Jules in Family");
        f.Telegram.Sent.Last().HtmlText.ShouldContain("hello shared");
        f.Telegram.Sent.Last().HtmlText.ShouldNotContain("no longer linked");

        // --- Phase 2: Dedicated per-agent Telegram bot for Ada ---
        // Duplicate BotId collision is rejected with 409 Conflict
        f.Telegram.ScriptGetMe(SecondBotToken, ok: true, new TelegramBotInfo("999000111", "dup_bot", "Dup"));
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, botToken = SecondBotToken }).ToUrl("/api/admin/channels/telegram/agents/ada");
            s.StatusCodeShouldBe(409);
        });

        // Valid unique BotId succeeds for Ada
        f.Telegram.ScriptGetMe(SecondBotToken, ok: true, new TelegramBotInfo("888000222", "ada_agent_bot", "Ada Bot"));
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, botToken = SecondBotToken }).ToUrl("/api/admin/channels/telegram/agents/ada");
            s.StatusCodeShouldBe(204);
        });

        var adminView = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<TelegramAdminView>();
        adminView!.AgentBots.Single(b => b.AgentId == "ada").BotHandle.ShouldBe("ada_agent_bot");

        // Already-linked Jeff taps /start on @ada_agent_bot -> recognized immediately with ZERO extra link code!
        f.Telegram.Reset();
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "ab-start", null, "/start", f.Clock.GetUtcNow(), TargetAgentId: "ada"),
            CancellationToken.None);
        var greet = f.Telegram.Sent.ShouldHaveSingleItem();
        greet.Token.ShouldBe(SecondBotToken);
        greet.HtmlText.ShouldContain("talking directly with Ada");

        // Message to @ada_agent_bot runs turn in Ada's private room and replies using SecondBotToken with clean chrome!
        f.Model.Script(new FakeStep(Text: "Reply on Ada's own bot."));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                await Sink.HandleMessageAsync(
                    new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "ab-1", null, "hi Ada", f.Clock.GetUtcNow(), TargetAgentId: "ada"),
                    CancellationToken.None)));

        var dedicatedReply = f.Telegram.Sent.Last();
        dedicatedReply.Token.ShouldBe(SecondBotToken);
        dedicatedReply.HtmlText.ShouldBe("Reply on Ada&#39;s own bot.");

        // DELETE agent bot removes config cleanly
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url("/api/admin/channels/telegram/agents/ada");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task telegram_yolo_command_confirms_activates_shows_in_status_and_turns_off()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["account_tool"]);
        await ConfigureTelegramAsync(fam.Jeff);
        await LinkViaTelegramAsync(fam.Jeff, "8001");

        // Start a conversation first so there is an active thread.
        f.Model.Script(new FakeStep(Text: "Hello from Jules."));
        await ReceiveDmAsync("8001", "y-1", "hi jules");

        // /yolo prompts with inline confirmation buttons instead of turning on immediately.
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "8001", "@jeffcj", "8001", true, "y-cmd-on", null, "/yolo", f.Clock.GetUtcNow()),
            CancellationToken.None);
        var prompt = f.Telegram.Sent.Last();
        prompt.HtmlText.ShouldContain("Turn on yolo mode");
        var enableBtn = prompt.Buttons!.Single(b => b.Label.Contains("Enable yolo"));
        prompt.Buttons!.ShouldContain(b => b.Label == "Cancel");

        // Tapping Enable activates 8h yolo on the active thread and updates the message.
        await Sink.HandleActionAsync(
            new ChannelInboundAction(TelegramChannel.Id, "cb-yolo-on", "8001", "8001", prompt.MessageId, enableBtn.Data, f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Callbacks.Last().Text.ShouldBe("Yolo on");
        f.Telegram.Edited.Last().HtmlText.ShouldContain("Yolo mode is on");

        // /status reports active yolo.
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "8001", "@jeffcj", "8001", true, "y-status", null, "/status", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent.Last().HtmlText.ShouldContain("Yolo: On until");

        // Turn-keyed tool call on the active thread now auto-approves under yolo without parking.
        f.Telegram.Reset();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c-y1", "account_tool", "{}")]));
        f.Model.Reply = _ => "Ran safely under yolo.";
        await ReceiveDmAsync("8001", "y-2", "do the thing");
        f.Telegram.Sent.Last().HtmlText.ShouldContain("Ran safely under yolo.");
        f.Telegram.Sent.ShouldNotContain(m => m.HtmlText.Contains("needs your OK"));

        // /yolo off disables immediately without a confirm prompt.
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "8001", "@jeffcj", "8001", true, "y-cmd-off", null, "/yolo off", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent.Last().HtmlText.ShouldContain("Yolo mode is off");

        // /status no longer reports yolo.
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "8001", "@jeffcj", "8001", true, "y-status-2", null, "/status", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent.Last().HtmlText.ShouldNotContain("Yolo: On");
    }

    [Fact]
    public async Task deactivated_person_is_refused_on_dm_interaction_and_link_code()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await ConfigureTelegramAsync(fam.Jeff);
        await LinkViaTelegramAsync(fam.Amanda, "9001", display: "@amanda");

        // Issue a link code for Amanda before deactivating; DeactivatePerson also deletes unused codes,
        // and we also seed a fresh code directly to test RedeemLinkCodeAsync's disabled-person check.
        var freshCode = "DEACT-CODE-1";
        Guid orgId;
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            orgId = (await session.LoadAsync<Meshstead.Orgs.Person>(fam.Amanda))!.OrgId;
            session.Store(new ChannelLinkCode
            {
                Id = ChannelLinkCodeFormat.Hash(freshCode),
                OrgId = orgId,
                PersonId = fam.Amanda,
                ChannelId = TelegramChannel.Id,
                CreatedAt = f.Clock.GetUtcNow(),
                ExpiresAt = f.Clock.GetUtcNow().AddMinutes(15),
            });
            await session.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/admin/people/{fam.Amanda}/deactivate");
            s.StatusCodeShouldBe(204);
        });

        // 1. Inbound DM from deactivated Amanda's linked Telegram account -> refused without running a turn.
        f.Telegram.Reset();
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "9001", "@amanda", "9001", true, "dm-disabled", null, "hello?", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent.ShouldContain(m => m.HtmlText.Contains("This account is currently unavailable."));

        // 2. Interactive callback from deactivated Amanda -> answered with "Account unavailable."
        f.Telegram.Reset();
        await Sink.HandleActionAsync(
            new ChannelInboundAction(TelegramChannel.Id, "cb-disabled", "9001", "9001", "msg-1", "cmd:new", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Callbacks.ShouldContain(c => c.Text == "Account unavailable.");

        // 3. Link code redemption for deactivated Amanda -> refused with "That link code is no longer valid."
        // Seed a code directly since DeactivatePerson purged the previous unused one.
        var (postDeactDisplay, _, postDeactHash) = ChannelLinkCodeFormat.Generate();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new ChannelLinkCode
            {
                Id = postDeactHash,
                OrgId = orgId,
                PersonId = fam.Amanda,
                ChannelId = TelegramChannel.Id,
                CreatedAt = f.Clock.GetUtcNow(),
                ExpiresAt = f.Clock.GetUtcNow().AddMinutes(15),
            });
            await session.SaveChangesAsync();
        }

        f.Telegram.Reset();
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "9002", "@amanda2", "9002", true, "dm-link-disabled", null, $"/link {postDeactDisplay}", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Telegram.Sent.ShouldContain(m => m.HtmlText.Contains("That link code is no longer valid."));
    }
}
