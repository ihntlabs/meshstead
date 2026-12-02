using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;

namespace Meshstead.Core.Tests;

public class ChannelTests
{
    [Fact]
    public void channel_ids_are_deterministic_and_distinct()
    {
        var orgId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var otherOrg = Guid.Parse("22222222-2222-2222-2222-222222222222");

        ChannelIds.ConfigId(orgId, "telegram").ShouldBe(ChannelIds.ConfigId(orgId, "telegram"));
        ChannelIds.ConfigId(orgId, "telegram").ShouldNotBe(ChannelIds.ConfigId(otherOrg, "telegram"));
        ChannelIds.AccountId("telegram", "12345").ShouldBe(ChannelIds.AccountId("telegram", "12345"));
        ChannelIds.AccountId("telegram", "12345").ShouldNotBe(ChannelIds.AccountId("discord", "12345"));
        ChannelIds.MessageLinkId("telegram", "100", "42").ShouldBe(ChannelIds.MessageLinkId("telegram", "100", "42"));
        ChannelIds.MessageLinkId("telegram", "100", "42").ShouldNotBe(ChannelIds.MessageLinkId("telegram", "100", "43"));
    }

    [Fact]
    public void link_code_generation_normalization_hashing_and_command_extraction()
    {
        var (display, token, hash) = ChannelLinkCodeFormat.Generate();

        display.Length.ShouldBe(14); // XXXX-XXXX-XXXX
        token.Length.ShouldBe(12);
        hash.Length.ShouldBe(64);
        ChannelLinkCodeFormat.Hash(token).ShouldBe(hash);

        foreach (var ch in token)
        {
            ChannelLinkCodeFormat.Alphabet.ShouldContain(ch);
            ch.ShouldNotBeOneOf('0', '1', 'I', 'L', 'O', 'U');
        }

        ChannelLinkCodeFormat.TryNormalize($"  {display.ToLowerInvariant()}  ", out var norm).ShouldBeTrue();
        norm.ShouldBe(token);

        ChannelLinkCodeFormat.TryExtractCommandCode($"/start {token}", out var fromStart).ShouldBeTrue();
        fromStart.ShouldBe(token);

        ChannelLinkCodeFormat.TryExtractCommandCode($"/link@my_mesh_bot {display}", out var fromLinkBot).ShouldBeTrue();
        fromLinkBot.ShouldBe(token);

        ChannelLinkCodeFormat.TryExtractBareCode(display, out var bare).ShouldBeTrue();
        bare.ShouldBe(token);

        ChannelLinkCodeFormat.TryExtractBareCode("hello there", out _).ShouldBeFalse();
        ChannelLinkCodeFormat.TryNormalize("ABCD-EFGH-I1L0", out _).ShouldBeFalse();
    }

    [Fact]
    public void approval_action_callback_data_fits_telegram_limit_and_roundtrips()
    {
        var token = ChannelApprovalAction.NewToken();
        var grant = ChannelApprovalAction.GrantData(token);
        var deny = ChannelApprovalAction.DenyData(token);

        Encoding.UTF8.GetByteCount(grant).ShouldBeLessThanOrEqualTo(64);
        Encoding.UTF8.GetByteCount(deny).ShouldBeLessThanOrEqualTo(64);

        ChannelApprovalAction.TryParseCallback(grant, out var isGrant, out var parsedToken).ShouldBeTrue();
        isGrant.ShouldBeTrue();
        parsedToken.ShouldBe(token);

        ChannelApprovalAction.TryParseCallback(deny, out isGrant, out parsedToken).ShouldBeTrue();
        isGrant.ShouldBeFalse();
        parsedToken.ShouldBe(token);

        ChannelApprovalAction.TryParseCallback("bad", out _, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("123456789:ABCDefgh_ijKLmnopQRSTuvwx", true)]
    [InlineData("  987654321:zyxwvutsrqponmlkjihgfed  ", true)]
    [InlineData("", false)]
    [InlineData("not-a-token-with-enough-length", false)]
    [InlineData("abc:ABCDefgh_ijKLmnopQRSTuvwx", false)]
    [InlineData("123456789:has space inside token", false)]
    [InlineData("123456:short", false)]
    public void telegram_token_policy_validates_shape(string input, bool expectedValid)
    {
        TelegramTokenPolicy.TryNormalize(input, out _, out var error).ShouldBe(expectedValid);
        if (!expectedValid) error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void telegram_formatter_escapes_html_and_splits_long_messages()
    {
        var chunks = TelegramFormatter.FormatChunks(
            "Jules <dev> & co",
            "Line 1 <script>alert(1)</script> & \"quotes\"",
            "https://meshstead.test/rooms/1/threads/2");

        chunks.Count.ShouldBe(1);
        chunks[0].ShouldContain("<b>Jules &lt;dev&gt; &amp; co</b>");
        chunks[0].ShouldContain("&lt;script&gt;alert(1)&lt;/script&gt; &amp;");
        chunks[0].ShouldContain("<a href=\"https://meshstead.test/rooms/1/threads/2\">Open in Meshstead</a>");

        var longParagraphs = string.Join("\n\n", Enumerable.Range(1, 45).Select(i => $"Paragraph {i}: " + new string('x', 120)));
        var multi = TelegramFormatter.FormatChunks("Report", longParagraphs, "https://meshstead.test/rooms/1/threads/2");

        multi.Count.ShouldBeGreaterThan(1);
        multi.ShouldAllBe(c => c.Length <= TelegramFormatter.MaxChunkChars);
        multi[0].ShouldStartWith("<b>Report</b>");
        multi[^1].ShouldContain("Open in Meshstead");
    }

    [Fact]
    public void telegram_update_parser_normalizes_dm_group_replies_and_callbacks()
    {
        var now = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var dm = new TelegramUpdate(
            100,
            Message: new TelegramMessage(
                MessageId: 42,
                Date: 1700000000,
                Chat: new TelegramChat(777, "private"),
                From: new TelegramUser(777, false, "Jeff", "Johnson", "jeffcj"),
                Text: "Check logs please",
                ReplyToMessage: new TelegramReplyMessage(41)));

        TelegramUpdateParser.TryParseMessage(dm, now, out var parsedDm).ShouldBeTrue();
        parsedDm!.IsDirectMessage.ShouldBeTrue();
        parsedDm.ExternalUserId.ShouldBe("777");
        parsedDm.ExternalSpaceId.ShouldBe("777");
        parsedDm.ExternalUserDisplay.ShouldBe("@jeffcj");
        parsedDm.ExternalMessageId.ShouldBe("42");
        parsedDm.ReplyToExternalMessageId.ShouldBe("41");
        parsedDm.Text.ShouldBe("Check logs please");

        var group = dm with
        {
            Message = dm.Message! with { Chat = new TelegramChat(-100555, "supergroup"), From = new TelegramUser(888, false, "Amanda") },
        };
        TelegramUpdateParser.TryParseMessage(group, now, out var parsedGroup).ShouldBeTrue();
        parsedGroup!.IsDirectMessage.ShouldBeFalse();
        parsedGroup.ExternalUserDisplay.ShouldBe("Amanda");

        var cb = new TelegramUpdate(
            101,
            CallbackQuery: new TelegramCallbackQuery(
                Id: "cbq-1",
                From: new TelegramUser(777, false, "Jeff", Username: "jeffcj"),
                Message: new TelegramMessage(99, 1700000010, new TelegramChat(777, "private")),
                Data: "ap:g:tok123"));

        TelegramUpdateParser.TryParseAction(cb, now, out var action).ShouldBeTrue();
        action!.InteractionId.ShouldBe("cbq-1");
        action.ExternalUserId.ShouldBe("777");
        action.ExternalSpaceId.ShouldBe("777");
        action.ExternalMessageId.ShouldBe("99");
        action.ActionData.ShouldBe("ap:g:tok123");
    }

    [Fact]
    public async Task telegram_bot_api_client_maps_outcomes_and_never_leaks_bot_token_in_errors()
    {
        const string secretToken = "123456789:SECRET_TOKEN_XYZ_999";
        var responses = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>();
        var capturedBodies = new List<string>();

        responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"id":123456789,"is_bot":true,"first_name":"Mesh Bot","username":"mesh_test_bot"}}""", Encoding.UTF8, "application/json"),
        });
        responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":777}}""", Encoding.UTF8, "application/json"),
        });
        responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"ok":false,"error_code":403,"description":"Forbidden: bot was blocked by the user"}""", Encoding.UTF8, "application/json"),
        });
        responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 5"}""", Encoding.UTF8, "application/json"),
        });
        responses.Enqueue(req => throw new HttpRequestException($"Connection failed for {req.RequestUri}"));
        responses.Enqueue(req => throw new HttpRequestException($"Connection failed for {req.RequestUri}"));

        var handler = new ScriptedHttpHandler(async (req, ct) =>
        {
            req.RequestUri.ShouldNotBeNull();
            req.RequestUri!.Scheme.ShouldBe("https");
            req.RequestUri.Host.ShouldBe("api.telegram.org");
            req.RequestUri.AbsolutePath.ShouldStartWith($"/bot{secretToken}/");
            if (req.Content is not null)
                capturedBodies.Add(await req.Content.ReadAsStringAsync(ct));
            return responses.Dequeue()(req);
        });

        var client = new TelegramBotApiClient(() => new HttpClient(handler, disposeHandler: false));

        var (ok, bot, err) = await client.GetMeAsync(secretToken, CancellationToken.None);
        ok.ShouldBeTrue();
        err.ShouldBeNull();
        bot!.Username.ShouldBe("mesh_test_bot");

        var sent = await client.SendMessageAsync(
            secretToken,
            "777",
            "<b>Title</b>",
            [new ChannelActionButton("Approve", "ap:g:abc")],
            "55",
            CancellationToken.None);
        sent.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        sent.ExternalMessageId.ShouldBe("777");
        using (var doc = JsonDocument.Parse(capturedBodies[0]))
        {
            doc.RootElement.GetProperty("chat_id").GetString().ShouldBe("777");
            doc.RootElement.GetProperty("reply_to_message_id").GetInt64().ShouldBe(55);
            doc.RootElement.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0].GetProperty("callback_data").GetString().ShouldBe("ap:g:abc");
        }

        var blocked = await client.SendMessageAsync(secretToken, "777", "hi", null, null, CancellationToken.None);
        blocked.Outcome.ShouldBe(ChannelSendOutcome.Unreachable);

        var throttled = await client.SendMessageAsync(secretToken, "777", "hi", null, null, CancellationToken.None);
        throttled.Outcome.ShouldBe(ChannelSendOutcome.TransientFailure);

        var netFail = await client.SendMessageAsync(secretToken, "777", "hi", null, null, CancellationToken.None);
        netFail.Outcome.ShouldBe(ChannelSendOutcome.TransientFailure);
        (netFail.Reason ?? "").ShouldNotContain(secretToken);

        var ex = await Should.ThrowAsync<ChannelTransientException>(
            () => client.GetUpdatesAsync(secretToken, 0, 10, CancellationToken.None));
        ex.Message.ShouldNotContain(secretToken);
    }

    private sealed class ScriptedHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
