using System.Text.Json;
using Meshstead.Channels;
using Meshstead.Channels.Slack;
using Meshstead.Web.Admin;
using Meshstead.Web.Channels;
using Meshstead.Web.Tests.Api;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Channels;

[Collection("meshstead")]
public class SlackChannelTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string BotToken = "xoxb-1234567890-1234567890123-SECRET_SLACK_BOT_0001";
    private const string AppToken = "xapp-1-A0123456789-0123456789012-SECRET_SLACK_APP_0002";
    private const string SecondBotToken = "xoxb-9876543210-9876543210987-SECOND_SLACK_BOT_9999";
    private const string SecondAppToken = "xapp-1-A9876543210-9876543210987-SECOND_SLACK_APP_8888";

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IChannelInboundSink Sink => f.Host.Services.GetRequiredService<IChannelInboundSink>();

    private async Task ConfigureSlackAsync(
        Guid adminId,
        string botToken = BotToken,
        string appToken = AppToken,
        bool enabled = true)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Put.Json(new { enabled, botToken, appToken }).ToUrl("/api/admin/channels/slack");
            s.StatusCodeShouldBe(204);
        });
    }

    private async Task<LinkCodeView> IssueCodeAsync(Guid personId)
    {
        var resp = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Url("/api/me/channels/slack/link-code");
            s.StatusCodeShouldBe(200);
        });
        return (await resp.ReadAsJsonAsync<LinkCodeView>())!;
    }

    private async Task LinkViaSlackAsync(Guid personId, string externalUserId, string spaceId, string msgId = "1733335200.000100", string? display = "amanda")
    {
        var code = await IssueCodeAsync(personId);
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(
                SlackChannel.Id,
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
    public async Task admin_slack_config_crud_validates_live_never_echoes_secrets_and_scrubs_both_tokens()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;

        var initial = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/slack");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<SlackAdminView>();

        initial!.Enabled.ShouldBeFalse();
        initial.BotTokenSet.ShouldBeFalse();
        initial.AppTokenSet.ShouldBeFalse();

        // Invalid token formats return 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = "bad-bot", appToken = AppToken }).ToUrl("/api/admin/channels/slack");
            s.StatusCodeShouldBe(400);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = BotToken, appToken = "bad-app" }).ToUrl("/api/admin/channels/slack");
            s.StatusCodeShouldBe(400);
        });

        // Failed auth.test returns 400
        f.Slack.ScriptAuthTest(SecondBotToken, ok: false, error: "Slack rejected this bot token.");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = SecondBotToken, appToken = SecondAppToken }).ToUrl("/api/admin/channels/slack");
            s.StatusCodeShouldBe(400);
        });

        await ConfigureSlackAsync(jeff);

        var viewText = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/slack");
            s.StatusCodeShouldBe(200);
        })).ReadAsTextAsync();

        viewText.ShouldNotContain(BotToken);
        viewText.ShouldNotContain(AppToken);
        var view = JsonSerializer.Deserialize<SlackAdminView>(viewText, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        view.Enabled.ShouldBeTrue();
        view.BotTokenSet.ShouldBeTrue();
        view.BotTokenLast4.ShouldBe("0001");
        view.AppTokenSet.ShouldBeTrue();
        view.AppTokenLast4.ShouldBe("0002");
        view.BotHandle.ShouldBe("meshstead_slack_bot");
        view.BotUserId.ShouldBe("U0123456789");

        // Both bot and app tokens must be registered in ChannelSecretStore for scrubbing
        var secretStore = f.Host.Services.GetRequiredService<ChannelSecretStore>();
        var secrets = await secretStore.ListAsync(CancellationToken.None);
        secrets.ShouldContain(BotToken);
        secrets.ShouldContain(AppToken);

        // Pause without re-entering tokens
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = false, botToken = (string?)null, appToken = (string?)null }).ToUrl("/api/admin/channels/slack");
            s.StatusCodeShouldBe(204);
        });

        var paused = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/slack");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<SlackAdminView>();
        paused!.Enabled.ShouldBeFalse();
        paused.BotTokenSet.ShouldBeTrue();
        paused.AppTokenSet.ShouldBeTrue();

        // Delete
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Delete.Url("/api/admin/channels/slack");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task admin_agent_slack_bot_crud_and_duplicate_conflict()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;
        await f.CreateAgentAsync(jeff, id: "ada", displayName: "Ada", provider: "fake");
        await ConfigureSlackAsync(jeff);

        f.Slack.ScriptAuthTest(SecondBotToken, ok: true, new SlackBotInfo("U9999999999", "ada_slack_bot", "Ada"));

        // Duplicate bot user ID conflicts (409)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = BotToken, appToken = SecondAppToken }).ToUrl("/api/admin/channels/slack/agents/ada");
            s.StatusCodeShouldBe(409);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = SecondBotToken, appToken = SecondAppToken }).ToUrl("/api/admin/channels/slack/agents/ada");
            s.StatusCodeShouldBe(204);
        });

        var view = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/admin/channels/slack");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<SlackAdminView>();

        var slot = view!.AgentBots.FirstOrDefault(b => b.AgentId == "ada");
        slot.ShouldNotBeNull();
        slot.Enabled.ShouldBeTrue();
        slot.BotTokenSet.ShouldBeTrue();
        slot.AppTokenSet.ShouldBeTrue();
        slot.BotHandle.ShouldBe("ada_slack_bot");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Delete.Url("/api/admin/channels/slack/agents/ada");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task slack_link_unlinked_refusal_non_dm_filtering_and_dm_turn_reply()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;
        await f.CreateAgentAsync(jeff, id: "ada", displayName: "Ada", provider: "fake");
        await ConfigureSlackAsync(jeff);

        // Stranger gets an unlinked notice without leaking org/agent details
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(SlackChannel.Id, "U_STRANGER", "stranger", "D_STRANGER", IsDirectMessage: true, "1733335190.000100", null, "hi", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Slack.Sent.Count.ShouldBe(1);
        f.Slack.Sent[0].ChannelId.ShouldBe("D_STRANGER");
        f.Slack.Sent[0].Text.ShouldContain("not linked");
        f.Slack.Sent[0].Text.ShouldNotContain("Ada");

        // Non-DM message produces zero outbound Slack replies
        var countBeforeNonDm = f.Slack.Sent.Count;
        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(SlackChannel.Id, "U_STRANGER", "stranger", "C_PUBLIC", IsDirectMessage: false, "1733335195.000100", null, "hi channel", f.Clock.GetUtcNow()),
            CancellationToken.None);
        f.Slack.Sent.Count.ShouldBe(countBeforeNonDm);

        await LinkViaSlackAsync(jeff, "U_JEFF_1", "D_JEFF_1");
        f.Slack.Reset();

        var myChannels = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/me/channels");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<List<MyChannelView>>();

        var slackView = myChannels!.First(c => c.ChannelId == SlackChannel.Id);
        slackView.Configured.ShouldBeTrue();
        slackView.Linked.ShouldBeTrue();

        f.Model.Script(new FakeStep(Text: "Hello Jeff from Ada on Slack!"));
        var inbound = new ChannelInboundMessage(
            SlackChannel.Id,
            "U_JEFF_1",
            "Jeff",
            "D_JEFF_1",
            IsDirectMessage: true,
            "1733335205.000200",
            null,
            "hello from slack",
            f.Clock.GetUtcNow());

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ => await Sink.HandleMessageAsync(inbound, CancellationToken.None)));

        f.Slack.Sent.ShouldContain(m => m.ChannelId == "D_JEFF_1" && m.BotToken == BotToken && m.Text.Contains("Hello Jeff from Ada on Slack!"));
    }

    [Fact]
    public async Task slack_approval_buttons_approve_pending_tool_call_and_update_message()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var amanda = (await f.AddPersonAsync(setup.PersonId, "Amanda")).PersonId;
        await f.CreateAgentAsync(setup.PersonId, provider: "fake", tools: ["danger_tool"]);
        await ConfigureSlackAsync(setup.PersonId);
        await LinkViaSlackAsync(amanda, "U_AMANDA_2", "D_AMANDA_2");
        f.Slack.Reset();

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c-sl-1", "danger_tool", "{}")]));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                await Sink.HandleMessageAsync(
                    new ChannelInboundMessage(
                        SlackChannel.Id,
                        "U_AMANDA_2",
                        "Amanda",
                        "D_AMANDA_2",
                        IsDirectMessage: true,
                        "1733335210.000100",
                        null,
                        "Please run danger_tool",
                        f.Clock.GetUtcNow()),
                    CancellationToken.None)));

        var approvalMsg = f.Slack.Sent.First(m => m.Blocks is { Length: > 0 });
        var blocksJson = JsonSerializer.Serialize(approvalMsg.Blocks);
        using var doc = JsonDocument.Parse(blocksJson);
        var actionsBlock = doc.RootElement.EnumerateArray().First(b => b.GetProperty("type").GetString() == "actions");
        var approveValue = actionsBlock.GetProperty("elements").EnumerateArray()
            .Select(e => e.GetProperty("value").GetString()!)
            .First(v => v.StartsWith("ap:g:", StringComparison.Ordinal));

        const string responseUrl = "https://hooks.slack.com/actions/T0123456789/12345/abc";
        f.Model.Script(new FakeStep(Text: "Danger tool finished cleanly on Slack."));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                await Sink.HandleActionAsync(
                    new ChannelInboundAction(
                        SlackChannel.Id,
                        responseUrl,
                        "U_AMANDA_2",
                        "D_AMANDA_2",
                        approvalMsg.Ts,
                        approveValue,
                        f.Clock.GetUtcNow()),
                    CancellationToken.None)));

        f.Slack.Responses.ShouldContain(r => r.ResponseUrl == responseUrl && r.Text == "Approved" && r.Ephemeral);
        f.Slack.Updated.ShouldContain(u => u.Ts == approvalMsg.Ts && u.Blocks != null && u.Blocks.Length == 0 && u.Text.Contains("Approved from Slack"));
        f.Slack.Sent.ShouldContain(m => m.ChannelId == "D_AMANDA_2" && m.Text.Contains("Danger tool finished cleanly on Slack."));
    }

    [Fact]
    public async Task dedicated_agent_slack_bot_routing_and_my_channels_view()
    {
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;
        await f.CreateAgentAsync(jeff, id: "ada", displayName: "Ada", provider: "fake");
        await ConfigureSlackAsync(jeff);

        f.Slack.ScriptAuthTest(SecondBotToken, ok: true, new SlackBotInfo("U9999999999", "ada_slack_bot", "Ada"));
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { enabled = true, botToken = SecondBotToken, appToken = SecondAppToken }).ToUrl("/api/admin/channels/slack/agents/ada");
            s.StatusCodeShouldBe(204);
        });

        await LinkViaSlackAsync(jeff, "U_JEFF_BOT", "D_JEFF_ORG");
        f.Slack.Reset();

        var myChannels = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/me/channels");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<List<MyChannelView>>();

        var sl = myChannels!.Single(c => c.ChannelId == SlackChannel.Id);
        sl.AgentBots.Count.ShouldBe(1);
        sl.AgentBots[0].AgentId.ShouldBe("ada");
        sl.AgentBots[0].BotHandle.ShouldBe("ada_slack_bot");

        f.Model.Script(new FakeStep(Text: "Dedicated Ada bot reply on Slack!"));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                await Sink.HandleMessageAsync(
                    new ChannelInboundMessage(
                        SlackChannel.Id,
                        "U_JEFF_BOT",
                        "Jeff",
                        "D_JEFF_ADA",
                        IsDirectMessage: true,
                        "1733335220.000100",
                        null,
                        "hello dedicated ada",
                        f.Clock.GetUtcNow(),
                        TargetAgentId: "ada"),
                    CancellationToken.None)));

        f.Slack.Sent.ShouldContain(m => m.ChannelId == "D_JEFF_ADA" && m.BotToken == SecondBotToken && m.Text.Contains("Dedicated Ada bot reply on Slack!"));
    }
}
