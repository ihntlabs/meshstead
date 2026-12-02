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
        var tg = list!.ShouldHaveSingleItem();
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
        afterUnlink!.ShouldHaveSingleItem().Linked.ShouldBeFalse();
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
        f.Telegram.Sent[^1].HtmlText.ShouldContain("Ada [ada]");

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

        // Post in shared room so Telegram receives an outbound notification carrying MessageId -> creates outbound ChannelMessageLink
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules ping shared room");
        var sharedBotMsg = f.Telegram.Sent[^1];
        sharedBotMsg.HtmlText.ShouldContain("Jules in Family");
        sharedBotMsg.HtmlText.ShouldContain("@jules ping shared room");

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
                    s.AsPerson(fam.Jeff);
                    s.Post.Json(new { text = "ring both channels" }).ToUrl($"/api/threads/{fam.PJThread}/messages");
                    s.StatusCodeShouldBe(202);
                });
            }));

        f.WebPush.Sent.Count.ShouldBe(1);
        f.Telegram.Sent.Count.ShouldBe(2);

        // 2. Delivery toggle off suppresses Telegram outbound while Web Push still delivers
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = false }).ToUrl("/api/me/channels/telegram/delivery");
            s.StatusCodeShouldBe(204);
        });
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "push only now");
        f.WebPush.Sent.Count.ShouldBe(2);
        f.Telegram.Sent.Count.ShouldBe(2);

        // 3. Re-enable delivery, then script 403 Unreachable -> auto-disables DeliveryEnabled on ChannelAccount
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true }).ToUrl("/api/me/channels/telegram/delivery");
            s.StatusCodeShouldBe(204);
        });
        f.Telegram.ScriptResult("7001", new ChannelOutboundResult(ChannelSendOutcome.Unreachable, null, 403, "Forbidden: blocked"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "user blocked bot");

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
}
