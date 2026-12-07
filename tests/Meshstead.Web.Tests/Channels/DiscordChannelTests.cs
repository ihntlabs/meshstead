using System.Text.Json;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Telegram;
using Meshstead.Identity;
using Meshstead.Web.Admin;
using Meshstead.Web.Channels;
using Meshstead.Web.Tests.Api;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Channels;

[Collection("meshstead")]
public class DiscordChannelTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string BotToken = "MTIzNDU2Nzg5MDEyMzQ1Njc4.Gabcde.SECRET_DISCORD_TOKEN_ABC_0001";
    private const string SecondBotToken = "OTg3NjU0MzIxMDk4NzY1NDMy.Gzyxwv.SECOND_DISCORD_TOKEN_XYZ_9999";

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IChannelInboundSink Sink => f.Host.Services.GetRequiredService<IChannelInboundSink>();

    private async Task ConfigureDiscordAsync(Guid adminId, string token = BotToken, bool enabled = true)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Put.Json(new { enabled, botToken = token }).ToUrl("/api/admin/channels/discord");
            s.StatusCodeShouldBe(204);
        });
    }

    private async Task<LinkCodeView> IssueCodeAsync(Guid personId)
    {
        var resp = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Url("/api/me/channels/discord/link-code");
            s.StatusCodeShouldBe(200);
        });
        return (await resp.ReadAsJsonAsync<LinkCodeView>())!;
    }

    private async Task<ChannelInboundMessage> ReceiveDmAsync(
        string userId,
        string spaceId,
        string msgId,
        string text,
        string? replyToMsgId = null,
        string? display = "@amanda",
        string? targetAgentId = null)
    {
        var inbound = new ChannelInboundMessage(
            DiscordChannel.Id,
            userId,
            display,
            spaceId,
            IsDirectMessage: true,
            msgId,
            replyToMsgId,
            text,
            f.Clock.GetUtcNow(),
            targetAgentId);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ => await Sink.HandleMessageAsync(inbound, CancellationToken.None)));
        return inbound;
    }

    private async Task LinkViaDiscordAsync(Guid personId, string externalUserId, string spaceId, string msgId = "1", string? display = "@amanda")
    {
        var code = await IssueCodeAsync(personId);
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(
                DiscordChannel.Id,
                externalUserId,
                display,
                spaceId,
                IsDirectMessage: true,
                msgId,
                null,
                $"/link {code.Code}",
                f.Clock.GetUtcNow()),
            CancellationToken.None);
    }

    [Fact]
    public async Task admin_discord_config_crud_validates_live_never_echoes_secret_and_registers_known_secrets()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;

        var initial = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/discord");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<DiscordAdminView>();

        initial!.Enabled.ShouldBeFalse();
        initial.TokenSet.ShouldBeFalse();
        initial.InviteUrl.ShouldBeNull();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = "too-short" }).ToUrl("/api/admin/channels/discord");
            s.StatusCodeShouldBe(400);
        });

        f.Discord.ScriptGetMe(SecondBotToken, ok: false, error: "Discord rejected this bot token.");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = SecondBotToken }).ToUrl("/api/admin/channels/discord");
            s.StatusCodeShouldBe(400);
        });

        await ConfigureDiscordAsync(jeff, BotToken, enabled: true);

        var viewText = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/discord");
            s.StatusCodeShouldBe(200);
        })).ReadAsTextAsync();

        viewText.ShouldNotContain(BotToken);
        var view = JsonSerializer.Deserialize<DiscordAdminView>(viewText, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        view.Enabled.ShouldBeTrue();
        view.TokenSet.ShouldBeTrue();
        view.TokenLast4.ShouldBe("0001");
        view.BotHandle.ShouldBe("meshstead_discord_bot");
        view.BotUserId.ShouldBe("123456789012345678");
        (view.InviteUrl ?? "").ShouldContain("client_id=123456789012345678");

        var secretStore = f.Host.Services.GetRequiredService<ChannelSecretStore>();
        var secrets = await secretStore.ListAsync(CancellationToken.None);
        secrets.ShouldContain(BotToken);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = false, botToken = (string?)null }).ToUrl("/api/admin/channels/discord");
            s.StatusCodeShouldBe(204);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Delete.Url("/api/admin/channels/discord");
            s.StatusCodeShouldBe(204);
        });

        var afterDelete = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/discord");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<DiscordAdminView>();

        afterDelete!.TokenSet.ShouldBeFalse();
    }

    [Fact]
    public async Task discord_linking_dm_roundtrip_and_commands_work_end_to_end()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;
        var amanda = (await f.AddPersonAsync(jeff, "Amanda")).PersonId;
        await f.CreateAgentAsync(jeff, id: "ada", displayName: "Ada", provider: "fake");
        await ConfigureDiscordAsync(jeff);

        // Stranger gets an unlinked notice
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(DiscordChannel.Id, "5001", "@stranger", "dm-stranger", true, "m1", null, "hi", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Discord.Sent.Count.ShouldBe(1);
        f.Discord.Sent[0].Content.ShouldContain("not linked");

        var code = await IssueCodeAsync(amanda);
        code.DeepLinkUrl.ShouldBe("https://discord.com/users/123456789012345678");

        // Redeem bare code in DM
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(DiscordChannel.Id, "777001", "@amanda", "dm-amanda", true, "m2", null, code.Code, f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Discord.Sent[^1].Content.ShouldContain("Linked to Meshstead as Amanda");

        // Ask default agent
        f.Model.Script(new FakeStep(Text: "Hello Amanda from Ada on Discord!"));
        await ReceiveDmAsync("777001", "dm-amanda", "m3", "Hey Ada, are you there?");

        f.Discord.Sent.ShouldContain(m => m.ChannelId == "dm-amanda" && m.Content.Contains("Hello Amanda from Ada on Discord!"));

        // /status & /unlink
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(DiscordChannel.Id, "777001", "@amanda", "dm-amanda", true, "m4", null, "/status", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Discord.Sent[^1].Content.ShouldContain("Agent: **Ada**");

        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(DiscordChannel.Id, "777001", "@amanda", "dm-amanda", true, "m5", null, "/unlink", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Discord.Sent[^1].Content.ShouldContain("Unlinked from Meshstead");
    }

    [Fact]
    public async Task discord_approval_buttons_approve_pending_tool_call_and_update_message()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var amanda = (await f.AddPersonAsync(setup.PersonId, "Amanda")).PersonId;
        await f.CreateAgentAsync(setup.PersonId, provider: "fake", tools: ["danger_tool"]);
        await ConfigureDiscordAsync(setup.PersonId);
        await LinkViaDiscordAsync(amanda, "777002", "dm-amanda-2");

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c-dc-1", "danger_tool", "{}")]));
        await ReceiveDmAsync("777002", "dm-amanda-2", "m10", "Please run danger_tool");

        var approvalMsg = f.Discord.Sent.First(m => m.Buttons is { Count: 2 });
        var approveBtn = approvalMsg.Buttons!.First(b => b.Data.StartsWith("ap:g:", StringComparison.Ordinal));

        f.Model.Script(new FakeStep(Text: "Danger tool finished cleanly on Discord."));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                await Sink.HandleActionAsync(
                    new ChannelInboundAction(
                        DiscordChannel.Id,
                        "int-99:tok-99",
                        "777002",
                        "dm-amanda-2",
                        approvalMsg.MessageId,
                        approveBtn.Data,
                        f.Clock.GetUtcNow()),
                    CancellationToken.None)));

        f.Discord.Interactions.ShouldContain(r => r.InteractionId == "int-99" && r.InteractionToken == "tok-99" && r.Content == "Approved");
        f.Discord.Edited.ShouldContain(e => e.MessageId == approvalMsg.MessageId && e.Content.Contains("Approved from Discord"));
        f.Discord.Sent.ShouldContain(m => m.ChannelId == "dm-amanda-2" && m.Content.Contains("Danger tool finished cleanly on Discord."));
    }

    [Fact]
    public async Task dedicated_agent_discord_bot_config_and_my_channels_view_work()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;
        await f.CreateAgentAsync(jeff, id: "ada", displayName: "Ada", provider: "fake");
        await ConfigureDiscordAsync(jeff, BotToken, enabled: true);

        f.Discord.ScriptGetMe(SecondBotToken, ok: true, new DiscordBotInfo("999888777666555444", "ada_discord_bot", "Ada Bot"));
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = SecondBotToken }).ToUrl("/api/admin/channels/discord/agents/ada");
            s.StatusCodeShouldBe(204);
        });

        var mine = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/me/channels");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<List<MyChannelView>>();

        var dc = mine!.Single(c => c.ChannelId == DiscordChannel.Id);
        dc.Configured.ShouldBeTrue();
        (dc.BotInviteUrl ?? "").ShouldContain("123456789012345678");
        dc.AgentBots.Count.ShouldBe(1);
        dc.AgentBots[0].AgentId.ShouldBe("ada");
        dc.AgentBots[0].OpenUrl.ShouldBe("https://discord.com/users/999888777666555444");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Delete.Url("/api/admin/channels/discord/agents/ada");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task discord_active_dm_suppresses_web_push_and_other_channels_even_when_proactive_notifications_off()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await ConfigureDiscordAsync(fam.Jeff);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, botToken = "123456789:SECRET_TELEGRAM_TOKEN_ABC_0001" }).ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(204);
        });

        await LinkViaDiscordAsync(fam.Jeff, "888001", "dm-jeff-1", msgId: "d1", display: "@jeffcj");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { agentId = "jules" }).ToUrl("/api/me/channels/discord/default-agent");
            s.StatusCodeShouldBe(204);
        });

        var tgCode = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url("/api/me/channels/telegram/link-code");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<LinkCodeView>();
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(TelegramChannel.Id, "7001", "@jeffcj", "7001", true, "t1", null, $"/link {tgCode!.Code}", f.Clock.GetUtcNow()),
            CancellationToken.None);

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
                endpoint = "https://fcm.googleapis.com/fcm/send/jeff-phone-discord-test",
                p256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8",
                auth = "tBHItJI5svbpez7KI4CCXg",
                label = "Jeff Phone",
            }).ToUrl("/api/me/push/devices");
            s.StatusCodeShouldBe(200);
        });

        f.Discord.Reset();
        f.Telegram.Reset();
        f.WebPush.Reset();

        // 1. Active Discord DM replies ONLY in Discord — no Web Push, no Telegram cross-ping.
        f.Model.Script(new FakeStep(Text: "Discord-only reply while notifications are on."));
        await ReceiveDmAsync("888001", "dm-jeff-1", "d2", "Hey Jules, check this", display: "@jeffcj");

        f.Discord.Sent.ShouldContain(m => m.ChannelId == "dm-jeff-1" && m.Content.Contains("Discord-only reply while notifications are on."));
        f.WebPush.Sent.ShouldBeEmpty();
        f.Telegram.Sent.ShouldBeEmpty();

        // 2. Turn off proactive Discord notifications: active DM STILL replies in Discord,
        //    while Web-initiated turns notify Web Push + Telegram without pinging Discord.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = false }).ToUrl("/api/me/channels/discord/delivery");
            s.StatusCodeShouldBe(204);
        });

        f.Model.Script(new FakeStep(Text: "Discord DM still replies with proactive notifications off."));
        await ReceiveDmAsync("888001", "dm-jeff-1", "d3", "Still here?", display: "@jeffcj");

        f.Discord.Sent.ShouldContain(m => m.ChannelId == "dm-jeff-1" && m.Content.Contains("Discord DM still replies with proactive notifications off."));
        f.WebPush.Sent.ShouldBeEmpty();
        f.Telegram.Sent.ShouldBeEmpty();

        var sentCountBeforeWeb = f.Discord.Sent.Count;
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Posted from Web UI");
        f.WebPush.Sent.Count.ShouldBe(1);
        f.Telegram.Sent.Count.ShouldBe(0);
        f.Discord.Sent.Count.ShouldBe(sentCountBeforeWeb);

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@Jeff proactive mention");
        f.WebPush.Sent.Count.ShouldBe(2);
        f.Telegram.Sent.Count.ShouldBe(1);
        f.Discord.Sent.Count.ShouldBe(sentCountBeforeWeb);
    }
}
