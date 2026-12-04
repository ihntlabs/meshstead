using System.Text.Json;
using Meshstead.Channels;
using Meshstead.Channels.Discord;

namespace Meshstead.Core.Tests;

public class DiscordChannelUnitTests
{
    private const string ValidToken = "MTIzNDU2Nzg5MDEyMzQ1Njc4.Gabcde.xyz1234567890abcdefghijklmnop";

    [Theory]
    [InlineData(ValidToken, true)]
    [InlineData("  Bot " + ValidToken + "  ", true)]
    [InlineData("", false)]
    [InlineData("short.token.here", false)]
    [InlineData("two.segments_only_0123456789012345678901234567890123456789", false)]
    [InlineData("has space.in_the.token_0123456789012345678901234567890123456", false)]
    public void discord_token_policy_validates_and_strips_bot_prefix(string input, bool expectedValid)
    {
        DiscordTokenPolicy.TryNormalize(input, out var normalized, out var error).ShouldBe(expectedValid);
        if (expectedValid)
            normalized.ShouldBe(ValidToken);
        else
            error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void discord_formatter_chunks_long_messages_and_preserves_fences()
    {
        var simple = DiscordFormatter.FormatChunks(
            "Jules",
            "Hello **Amanda**!",
            "https://meshstead.test/rooms/1/threads/2");

        simple.Count.ShouldBe(1);
        simple[0].ShouldContain("**Jules**");
        simple[0].ShouldContain("[Open in Meshstead](<https://meshstead.test/rooms/1/threads/2>)");

        var codeLines = string.Join('\n', Enumerable.Range(1, 90).Select(i => $"Console.WriteLine(\"line {i} with enough padding to exceed 1950 chars\");"));
        var longBody = $"Here is the script:\n\n```csharp\n{codeLines}\n```\n\nDone.";
        var chunks = DiscordFormatter.FormatChunks("Report", longBody, "https://meshstead.test/rooms/1/threads/2");

        chunks.Count.ShouldBeGreaterThan(1);
        chunks.ShouldAllBe(c => c.Length <= DiscordFormatter.MaxChunkChars);
        chunks[0].ShouldStartWith("**Report**");
        chunks[0].ShouldEndWith("```");
        chunks[1].ShouldStartWith("```csharp\n");
        chunks[^1].ShouldContain("Open in Meshstead");
    }

    [Fact]
    public void discord_event_parser_normalizes_dm_guild_buttons_and_slash_commands()
    {
        var now = new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);

        var dmMsg = new DiscordMessage(
            "9001",
            "dm-chan-1",
            GuildId: null,
            Content: "  hello Bill  ",
            Timestamp: "2026-12-04T18:00:00Z",
            Author: new DiscordUser("555", "amanda", "Amanda"),
            MessageReference: new DiscordMessageReference("8999"));

        DiscordEventParser.TryParseMessage(dmMsg, now, out var parsedDm, "bill").ShouldBeTrue();
        parsedDm!.ChannelId.ShouldBe(DiscordChannel.Id);
        parsedDm.IsDirectMessage.ShouldBeTrue();
        parsedDm.ExternalUserId.ShouldBe("555");
        parsedDm.ExternalUserDisplay.ShouldBe("@amanda");
        parsedDm.ExternalSpaceId.ShouldBe("dm-chan-1");
        parsedDm.ReplyToExternalMessageId.ShouldBe("8999");
        parsedDm.Text.ShouldBe("hello Bill");
        parsedDm.TargetAgentId.ShouldBe("bill");

        var botMsg = dmMsg with { Author = new DiscordUser("111", "meshstead_bot", Bot: true) };
        DiscordEventParser.TryParseMessage(botMsg, now, out _).ShouldBeFalse();

        var guildMsg = dmMsg with { GuildId = "guild-1" };
        DiscordEventParser.TryParseMessage(guildMsg, now, out var parsedGuild).ShouldBeTrue();
        parsedGuild!.IsDirectMessage.ShouldBeFalse();

        var button = new DiscordInteraction(
            "int-1",
            "app-1",
            DiscordEventParser.InteractionTypeMessageComponent,
            "tok-secret",
            ChannelId: "dm-chan-1",
            User: new DiscordUser("555", "amanda"),
            Message: new DiscordMessage("9002", "dm-chan-1"),
            Data: new DiscordInteractionData(CustomId: "ap:g:tok123"));

        DiscordEventParser.TryParseButtonAction(button, now, out var action).ShouldBeTrue();
        action!.InteractionId.ShouldBe("int-1:tok-secret");
        action.ActionData.ShouldBe("ap:g:tok123");
        action.ExternalMessageId.ShouldBe("9002");

        var slash = new DiscordInteraction(
            "int-2",
            "app-1",
            DiscordEventParser.InteractionTypeApplicationCommand,
            "tok-slash",
            ChannelId: "dm-chan-1",
            User: new DiscordUser("555", "amanda"),
            Data: new DiscordInteractionData(
                Name: "link",
                Options: [new DiscordInteractionOption("code", JsonDocument.Parse("\"ABCD-EFGH-2345\"").RootElement)]));

        DiscordEventParser.TryParseSlashCommand(slash, now, out var slashMsg).ShouldBeTrue();
        slashMsg!.IsDirectMessage.ShouldBeTrue();
        slashMsg.Text.ShouldBe("/link ABCD-EFGH-2345");
    }

    [Fact]
    public async Task discord_channel_sends_chunks_and_answers_interactions()
    {
        var api = new FakeDiscordApi();
        var channel = new DiscordChannel(api);

        var res = await channel.SendAsync(
            ValidToken,
            new ChannelOutboundMessage(
                Guid.NewGuid(),
                "dm-1",
                "Approval needed",
                "Run `git status`?",
                Actions: [new ChannelActionButton("Approve", "ap:g:1"), new ChannelActionButton("Deny", "ap:d:1")],
                ReplyToExternalMessageId: "777"),
            CancellationToken.None);

        res.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        api.Sent.Count.ShouldBe(1);
        api.Sent[0].Buttons!.Count.ShouldBe(2);
        api.Sent[0].ReplyTo.ShouldBe("777");

        await channel.AnswerInteractionAsync(ValidToken, "int-1:tok-1", "Approved", CancellationToken.None);
        api.Responses.Count.ShouldBe(1);
        api.Responses[0].CallbackType.ShouldBe(4);
        api.Responses[0].Ephemeral.ShouldBeTrue();
        api.Responses[0].Content.ShouldBe("Approved");

        await channel.AnswerInteractionAsync(ValidToken, "int-2:tok-2", null, CancellationToken.None);
        api.Responses[1].CallbackType.ShouldBe(6);
        api.Responses[1].Ephemeral.ShouldBeFalse();
    }

    private sealed class FakeDiscordApi : IDiscordBotApi
    {
        public List<(string ChannelId, string Content, IReadOnlyList<ChannelActionButton>? Buttons, string? ReplyTo)> Sent { get; } = [];
        public List<(string Id, string Token, int CallbackType, string? Content, bool Ephemeral)> Responses { get; } = [];

        public Task<(bool Ok, DiscordBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct) =>
            Task.FromResult<(bool, DiscordBotInfo?, string?)>((true, new DiscordBotInfo("12345", "meshstead_bot", "Meshstead"), null));

        public Task<string> GetGatewayUrlAsync(string token, CancellationToken ct) =>
            Task.FromResult("wss://gateway.discord.gg");

        public Task<ChannelOutboundResult> SendMessageAsync(
            string token,
            string channelId,
            string content,
            IReadOnlyList<ChannelActionButton>? buttons,
            string? replyToMessageId,
            CancellationToken ct)
        {
            Sent.Add((channelId, content, buttons, replyToMessageId));
            return Task.FromResult(new ChannelOutboundResult(ChannelSendOutcome.Sent, "msg-1", 200));
        }

        public Task EditMessageAsync(string token, string channelId, string messageId, string content, bool clearButtons, CancellationToken ct) =>
            Task.CompletedTask;

        public Task RespondToInteractionAsync(string interactionId, string interactionToken, int callbackType, string? content, bool ephemeral, CancellationToken ct)
        {
            Responses.Add((interactionId, interactionToken, callbackType, content, ephemeral));
            return Task.CompletedTask;
        }

        public Task DeleteOriginalInteractionResponseAsync(string applicationId, string interactionToken, CancellationToken ct) =>
            Task.CompletedTask;

        public Task SendTypingAsync(string token, string channelId, CancellationToken ct) =>
            Task.CompletedTask;

        public Task RegisterGlobalCommandsAsync(string token, string applicationId, IReadOnlyList<ChannelCommand> commands, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
