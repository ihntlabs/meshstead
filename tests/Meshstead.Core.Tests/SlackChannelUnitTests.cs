using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Meshstead.Channels;
using Meshstead.Channels.Slack;

namespace Meshstead.Core.Tests;

public class SlackChannelUnitTests
{
    private const string ValidBotToken = "xoxb-1234567890-1234567890123-AbCdEfGhIjKlMnOpQrStUvWx";
    private const string ValidAppToken = "xapp-1-A0123456789-0123456789012-abcdef0123456789abcdef0123456789";

    [Theory]
    [InlineData(ValidBotToken, true)]
    [InlineData("  Bearer " + ValidBotToken + "  ", true)]
    [InlineData("", false)]
    [InlineData("xoxb-short", false)]
    [InlineData("xapp-1-A0123456789-0123456789012-abcdef0123456789", false)]
    [InlineData("xoxb-has space-12345678901234567890", false)]
    public void slack_bot_token_policy_validates_and_strips_bearer(string input, bool expectedValid)
    {
        SlackTokenPolicy.TryNormalizeBotToken(input, out var normalized, out var error).ShouldBe(expectedValid);
        if (expectedValid)
            normalized.ShouldBe(ValidBotToken);
        else
            error.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(ValidAppToken, true)]
    [InlineData("  Bearer " + ValidAppToken + "  ", true)]
    [InlineData("", false)]
    [InlineData("xapp-short", false)]
    [InlineData("xoxb-1234567890-1234567890123-AbCdEfGhIjKlMnOp", false)]
    public void slack_app_token_policy_validates_and_strips_bearer(string input, bool expectedValid)
    {
        SlackTokenPolicy.TryNormalizeAppToken(input, out var normalized, out var error).ShouldBe(expectedValid);
        if (expectedValid)
            normalized.ShouldBe(ValidAppToken);
        else
            error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void slack_formatter_converts_mrkdwn_chunks_long_messages_and_preserves_fences()
    {
        var simple = SlackFormatter.FormatChunks(
            "Jules",
            "Hello **Amanda**! See [docs](https://meshstead.test/docs) and `**keep**`.",
            "https://meshstead.test/rooms/1/threads/2");

        simple.Count.ShouldBe(1);
        simple[0].ShouldContain("*Jules*");
        simple[0].ShouldContain("Hello *Amanda*!");
        simple[0].ShouldContain("<https://meshstead.test/docs|docs>");
        simple[0].ShouldContain("`**keep**`");
        simple[0].ShouldContain("<https://meshstead.test/rooms/1/threads/2|Open in Meshstead>");

        var codeLines = string.Join('\n', Enumerable.Range(1, 140).Select(i => $"Console.WriteLine(\"line {i} with enough padding to exceed 2900 chars\");"));
        var longBody = $"Here is the script:\n\n```csharp\n{codeLines}\n```\n\nDone.";
        var chunks = SlackFormatter.FormatChunks("Report", longBody, "https://meshstead.test/rooms/1/threads/2");

        chunks.Count.ShouldBeGreaterThan(1);
        chunks.ShouldAllBe(c => c.Length <= SlackFormatter.MaxChunkChars);
        chunks[0].ShouldStartWith("*Report*");
        chunks[0].ShouldEndWith("```");
        chunks[1].ShouldStartWith("```csharp\n");
        chunks[^1].ShouldContain("Open in Meshstead");
    }

    [Fact]
    public void slack_event_parser_normalizes_dm_files_block_actions_and_slash_commands()
    {
        var now = new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);

        var dmEvt = new SlackMessageEvent(
            Type: "message",
            Subtype: null,
            Channel: "D01234567",
            ChannelType: "im",
            User: "U01234567",
            BotId: null,
            Text: "  hello Bill  ",
            Ts: "1733335200.000100",
            ThreadTs: "1733335100.000050");

        SlackEventParser.TryParseMessage(dmEvt, now, out var parsedDm, "bill", "Amanda").ShouldBeTrue();
        parsedDm!.ChannelId.ShouldBe(SlackChannel.Id);
        parsedDm.IsDirectMessage.ShouldBeTrue();
        parsedDm.ExternalUserId.ShouldBe("U01234567");
        parsedDm.ExternalUserDisplay.ShouldBe("Amanda");
        parsedDm.ExternalSpaceId.ShouldBe("D01234567");
        parsedDm.ExternalMessageId.ShouldBe("1733335200.000100");
        parsedDm.ExternalThreadId.ShouldBe("1733335100.000050");
        parsedDm.Text.ShouldBe("hello Bill");
        parsedDm.TargetAgentId.ShouldBe("bill");

        var botEvt = dmEvt with { BotId = "B01234567" };
        SlackEventParser.TryParseMessage(botEvt, now, out _).ShouldBeFalse();

        var editedEvt = dmEvt with { Subtype = "message_changed" };
        SlackEventParser.TryParseMessage(editedEvt, now, out _).ShouldBeFalse();

        var audioEvt = new SlackMessageEvent(
            Type: "message",
            Subtype: "file_share",
            Channel: "D01234567",
            ChannelType: "im",
            User: "U01234567",
            Text: "",
            Ts: "1733335201.000200",
            Files: [new SlackFile("F1", "voice.ogg", Mimetype: "audio/ogg", Size: 1234, UrlPrivateDownload: "https://files.slack.com/files-pri/T1-F1/download/voice.ogg")]);
        SlackEventParser.TryParseMessage(audioEvt, now, out var parsedAudio).ShouldBeTrue();
        parsedAudio!.Attachments.ShouldNotBeNull();
        parsedAudio.Attachments!.Count.ShouldBe(1);
        parsedAudio.Attachments[0].Kind.ShouldBe("audio");

        var interaction = new SlackInteractionPayload(
            Type: "block_actions",
            User: new SlackInteractionUser("U01234567", "amanda"),
            Channel: new SlackInteractionChannel("D01234567"),
            Message: new SlackInteractionMessage("1733335200.000100"),
            Actions: [new SlackBlockAction("ap:g:tok123", "ap:g:tok123")],
            ResponseUrl: "https://hooks.slack.com/actions/T1/123/abc");

        SlackEventParser.TryParseBlockAction(interaction, now, out var action).ShouldBeTrue();
        action!.InteractionId.ShouldBe("https://hooks.slack.com/actions/T1/123/abc");
        action.ActionData.ShouldBe("ap:g:tok123");
        action.ExternalMessageId.ShouldBe("1733335200.000100");

        var slash = new SlackSlashCommandPayload(
            Command: "/link",
            Text: "ABCD-EFGH-2345",
            UserId: "U01234567",
            UserName: "amanda",
            ChannelId: "D01234567",
            TriggerId: "trig-1");

        SlackEventParser.TryParseSlashCommand(slash, now, out var slashMsg).ShouldBeTrue();
        slashMsg!.IsDirectMessage.ShouldBeTrue();
        slashMsg.Text.ShouldBe("/link ABCD-EFGH-2345");

        // Non-DM filtering
        var publicEvt = dmEvt with { Channel = "C01234567", ChannelType = "channel" };
        SlackEventParser.TryParseMessage(publicEvt, now, out var parsedPublic).ShouldBeTrue();
        parsedPublic!.IsDirectMessage.ShouldBeFalse();

        var publicInteraction = interaction with { Channel = new SlackInteractionChannel("C01234567") };
        SlackEventParser.TryParseBlockAction(publicInteraction, now, out _).ShouldBeFalse();

        var noChannelInteraction = interaction with { Channel = null, Container = null };
        SlackEventParser.TryParseBlockAction(noChannelInteraction, now, out _).ShouldBeFalse();

        var publicSlash = slash with { ChannelId = "C01234567" };
        SlackEventParser.TryParseSlashCommand(publicSlash, now, out var parsedPublicSlash).ShouldBeTrue();
        parsedPublicSlash!.IsDirectMessage.ShouldBeFalse();
    }

    [Fact]
    public async Task slack_channel_sends_chunks_updates_and_validates_attachment_hosts()
    {
        var api = new FakeSlackApi();
        var channel = new SlackChannel(api);

        var res = await channel.SendAsync(
            ValidBotToken,
            new ChannelOutboundMessage(
                Guid.NewGuid(),
                "D01234567",
                "Approval",
                "Allow **read_file**?",
                Actions: [new ChannelActionButton("Approve", "ap:g:1"), new ChannelActionButton("Deny", "ap:d:1")]));

        res.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        api.Posted.Count.ShouldBe(1);
        api.Posted[0].Blocks.ShouldNotBeNull();

        await channel.UpdateAsync(ValidBotToken, new ChannelMessageUpdate("D01234567", "1733335200.000100", "Approved", ClearActions: true));
        api.Updated.Count.ShouldBe(1);
        api.Updated[0].Blocks.ShouldNotBeNull();
        api.Updated[0].Blocks!.Length.ShouldBe(0);

        await channel.AnswerInteractionAsync(ValidBotToken, "https://hooks.slack.com/actions/T1/1/x", "Recorded");
        api.Responses.Count.ShouldBe(1);

        var badHost = new SlackApiClient(() => new HttpClient());
        (await badHost.DownloadAttachmentAsync(ValidBotToken, "https://evil.example/file.ogg", 1024, CancellationToken.None)).ShouldBeNull();
        (await badHost.DownloadAttachmentAsync(ValidBotToken, "http://files.slack.com/file.ogg", 1024, CancellationToken.None)).ShouldBeNull();
        (await badHost.DownloadAttachmentAsync(ValidBotToken, "https://user:pass@files.slack.com/file.ogg", 1024, CancellationToken.None)).ShouldBeNull();
        (await badHost.DownloadAttachmentAsync(ValidBotToken, "https://files.slack.com:8443/file.ogg", 1024, CancellationToken.None)).ShouldBeNull();
        (await badHost.DownloadAttachmentAsync(ValidBotToken, "https://files.slack.com.evil.test/file.ogg", 1024, CancellationToken.None)).ShouldBeNull();
        SlackApiClient.IsAllowedSlackFileUrl("https://files.slack.com/files-pri/T1-F1/download/voice.ogg", out _).ShouldBeTrue();
        SlackApiClient.IsAllowedSlackFileUrl("https://files-origin.slack.com/files-pri/T1-F1/download/voice.ogg", out _).ShouldBeTrue();

        SlackApiClient.IsAllowedResponseUrl("https://hooks.slack.com/actions/T1/1/x", out _).ShouldBeTrue();
        SlackApiClient.IsAllowedResponseUrl("https://evil.example/actions/T1/1/x", out _).ShouldBeFalse();
        SlackApiClient.IsAllowedResponseUrl("http://hooks.slack.com/actions/T1/1/x", out _).ShouldBeFalse();
        SlackApiClient.IsAllowedResponseUrl("https://user@hooks.slack.com/actions/T1/1/x", out _).ShouldBeFalse();
        SlackApiClient.IsAllowedResponseUrl("https://hooks.slack.com:8443/actions/T1/1/x", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task slack_socket_client_acks_envelopes_dispatches_events_and_handles_malformed_payloads()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acks = new List<string>();
        var serverTask = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            await using var stream = tcp.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            string? key = null;
            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (string.IsNullOrEmpty(line)) break;
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                    key = line["Sec-WebSocket-Key:".Length..].Trim();
            }

            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            var handshake = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake));

            using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));

            async Task SendAndReadAckAsync(string json)
            {
                await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
                var buf = new byte[4096];
                var res = await ws.ReceiveAsync(buf, CancellationToken.None);
                acks.Add(Encoding.UTF8.GetString(buf, 0, res.Count));
            }

            await ws.SendAsync(Encoding.UTF8.GetBytes("""{"type":"hello"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
            await SendAndReadAckAsync("""{"envelope_id":"env-1","type":"events_api","payload":{"event":{"type":"message","channel":"D1","channel_type":"im","user":"U1","text":"hi","ts":"1733335200.000100"}}}""");
            await SendAndReadAckAsync("""{"envelope_id":"env-bad","type":"events_api","payload":"not-an-object"}""");
            await SendAndReadAckAsync("""{"envelope_id":"env-2","type":"interactive","payload":{"type":"block_actions","user":{"id":"U1"},"channel":{"id":"D1"},"actions":[{"action_id":"ap:g:1","value":"ap:g:1"}]}}""");
            await SendAndReadAckAsync("""{"envelope_id":"env-3","type":"slash_commands","payload":{"command":"/status","user_id":"U1","channel_id":"D1"}}""");
            await ws.SendAsync(Encoding.UTF8.GetBytes("""{"type":"disconnect","reason":"refresh_requested"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
        });

        var client = new SlackSocketClient();
        var helloCount = 0;
        var messages = new List<SlackMessageEvent>();
        var interactions = new List<SlackInteractionPayload>();
        var slashes = new List<SlackSlashCommandPayload>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.RunSessionAsync(
            $"ws://127.0.0.1:{port}/",
            () => { helloCount++; return Task.CompletedTask; },
            m => { messages.Add(m); return Task.CompletedTask; },
            i => { interactions.Add(i); return Task.CompletedTask; },
            s => { slashes.Add(s); return Task.CompletedTask; },
            cts.Token);

        await serverTask;

        helloCount.ShouldBe(1);
        messages.Count.ShouldBe(1);
        messages[0].Text.ShouldBe("hi");
        interactions.Count.ShouldBe(1);
        slashes.Count.ShouldBe(1);
        acks.Count.ShouldBe(4);
        acks[0].ShouldContain("\"envelope_id\":\"env-1\"");
        acks[1].ShouldContain("\"envelope_id\":\"env-bad\"");
        acks[2].ShouldContain("\"envelope_id\":\"env-2\"");
        acks[3].ShouldContain("\"envelope_id\":\"env-3\"");
    }

    private sealed class FakeSlackApi : ISlackApi
    {
        public List<(string ChannelId, string Text, object[]? Blocks)> Posted { get; } = [];
        public List<(string ChannelId, string Ts, string Text, object[]? Blocks)> Updated { get; } = [];
        public List<(string ResponseUrl, string Text)> Responses { get; } = [];

        public Task<(bool Ok, SlackBotInfo? Bot, string? Error)> AuthTestAsync(string botToken, CancellationToken ct) =>
            Task.FromResult<(bool, SlackBotInfo?, string?)>((true, new SlackBotInfo("U_BOT", "meshstead_bot", "Meshstead"), null));

        public Task<string> OpenSocketConnectionAsync(string appToken, CancellationToken ct) =>
            Task.FromResult("wss://wss-primary.slack.com/link/?ticket=test");

        public Task<ChannelOutboundResult> PostMessageAsync(string botToken, string channelId, string text, object[]? blocks, string? threadTs, CancellationToken ct)
        {
            Posted.Add((channelId, text, blocks));
            return Task.FromResult(new ChannelOutboundResult(ChannelSendOutcome.Sent, "1733335200.000100", 200));
        }

        public Task UpdateMessageAsync(string botToken, string channelId, string ts, string text, object[]? blocks, CancellationToken ct)
        {
            Updated.Add((channelId, ts, text, blocks));
            return Task.CompletedTask;
        }

        public Task PostResponseUrlAsync(string responseUrl, string text, bool ephemeral, CancellationToken ct)
        {
            Responses.Add((responseUrl, text));
            return Task.CompletedTask;
        }

        public Task<string?> GetUserDisplayNameAsync(string botToken, string userId, CancellationToken ct) =>
            Task.FromResult<string?>("Amanda");
    }
}
