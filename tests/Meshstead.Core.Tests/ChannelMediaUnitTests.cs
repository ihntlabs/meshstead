using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;

namespace Meshstead.Core.Tests;

public sealed class ChannelMediaUnitTests
{
    private const string TelegramToken = "123456789:ABCDefgh_ijKLmnopQRSTuvwx";
    private const string DiscordToken = "MTIzNDU2Nzg5MDEyMzQ1Njc4.Gabcde.xyz1234567890abcdefghijklmnop";
    private const string SlackBotToken = "xoxb-1234567890-1234567890123-AbCdEfGhIjKlMnOpQrStUvWx";

    [Fact]
    public void telegram_update_parser_extracts_largest_photo_under_20mb_and_documents()
    {
        var now = new DateTimeOffset(2026, 12, 12, 6, 0, 0, TimeSpan.Zero);

        var photoUpdate = new TelegramUpdate(
            1,
            new TelegramMessage(
                10,
                now.ToUnixTimeSeconds(),
                new TelegramChat(555, "private"),
                new TelegramUser(555, false, "Amanda"),
                Caption: null,
                Photo:
                [
                    new TelegramPhotoSize("small_id", 100, 100, 5_000),
                    new TelegramPhotoSize("best_id", 1280, 720, 450_000),
                    new TelegramPhotoSize("too_big_id", 4000, 3000, 25 * 1024 * 1024),
                ]));

        TelegramUpdateParser.TryParseMessage(photoUpdate, now, out var parsedPhoto).ShouldBeTrue();
        parsedPhoto!.Text.ShouldBe("");
        parsedPhoto.Attachments.ShouldNotBeNull();
        parsedPhoto.Attachments!.Count.ShouldBe(1);
        parsedPhoto.Attachments[0].Kind.ShouldBe("image");
        parsedPhoto.Attachments[0].FileIdOrUrl.ShouldBe("best_id");
        parsedPhoto.Attachments[0].ContentType.ShouldBe("image/jpeg");

        var pdfUpdate = new TelegramUpdate(
            2,
            new TelegramMessage(
                11,
                now.ToUnixTimeSeconds(),
                new TelegramChat(555, "private"),
                new TelegramUser(555, false, "Amanda"),
                Caption: "Review this invoice",
                Document: new TelegramDocument("doc_pdf_1", "invoice.pdf", "application/pdf", 12_345)));

        TelegramUpdateParser.TryParseMessage(pdfUpdate, now, out var parsedPdf).ShouldBeTrue();
        parsedPdf!.Text.ShouldBe("Review this invoice");
        parsedPdf.Attachments!.Single().Kind.ShouldBe("file");
        parsedPdf.Attachments![0].FileName.ShouldBe("invoice.pdf");
        parsedPdf.Attachments![0].ContentType.ShouldBe("application/pdf");

        var pngDocUpdate = new TelegramUpdate(
            3,
            new TelegramMessage(
                12,
                now.ToUnixTimeSeconds(),
                new TelegramChat(555, "private"),
                new TelegramUser(555, false, "Amanda"),
                Document: new TelegramDocument("doc_png_1", "diagram.png", "image/png", 8_000)));

        TelegramUpdateParser.TryParseMessage(pngDocUpdate, now, out var parsedPngDoc).ShouldBeTrue();
        parsedPngDoc!.Attachments!.Single().Kind.ShouldBe("image");
    }

    [Fact]
    public void discord_event_parser_extracts_images_pdfs_and_audio_attachments()
    {
        var now = new DateTimeOffset(2026, 12, 12, 6, 0, 0, TimeSpan.Zero);
        var msg = new DiscordMessage(
            "m1",
            "dm-1",
            GuildId: null,
            Content: "",
            Author: new DiscordUser("u1", "amanda"),
            Attachments:
            [
                new DiscordAttachment("a1", "chart.png", "image/png", 1024, "https://cdn.discordapp.com/attachments/1/2/chart.png"),
                new DiscordAttachment("a2", "spec.pdf", "application/pdf", 2048, "https://media.discordapp.net/attachments/1/2/spec.pdf"),
                new DiscordAttachment("a3", "voice.ogg", "audio/ogg", 512, "https://cdn.discordapp.com/attachments/1/2/voice.ogg"),
            ]);

        DiscordEventParser.TryParseMessage(msg, now, out var parsed).ShouldBeTrue();
        parsed!.Text.ShouldBe("");
        parsed.Attachments.ShouldNotBeNull();
        parsed.Attachments!.Select(a => a.Kind).ShouldBe(["image", "file", "audio"]);
        parsed.Attachments[0].FileName.ShouldBe("chart.png");
        parsed.Attachments[1].FileName.ShouldBe("spec.pdf");
    }

    [Fact]
    public void slack_event_parser_extracts_images_pdfs_and_audio_from_file_share()
    {
        var now = new DateTimeOffset(2026, 12, 12, 6, 0, 0, TimeSpan.Zero);
        var evt = new SlackMessageEvent(
            Type: "message",
            Subtype: "file_share",
            Channel: "D01234567",
            ChannelType: "im",
            User: "U01234567",
            Text: "",
            Ts: "1733335205.000100",
            Files:
            [
                new SlackFile("F1", "photo.webp", Mimetype: "image/webp", Size: 4000, UrlPrivateDownload: "https://files.slack.com/files-pri/T1-F1/download/photo.webp"),
                new SlackFile("F2", "report.pdf", Mimetype: "application/pdf", Size: 9000, UrlPrivate: "https://files.slack.com/files-pri/T1-F2/report.pdf"),
                new SlackFile("F3", "clip.ogg", Mimetype: "audio/ogg", Size: 1000, UrlPrivateDownload: "https://files.slack.com/files-pri/T1-F3/download/clip.ogg"),
            ]);

        SlackEventParser.TryParseMessage(evt, now, out var parsed).ShouldBeTrue();
        parsed!.Text.ShouldBe("");
        parsed.Attachments.ShouldNotBeNull();
        parsed.Attachments!.Select(a => a.Kind).ShouldBe(["image", "file", "audio"]);
        parsed.Attachments[1].FileIdOrUrl.ShouldBe("https://files.slack.com/files-pri/T1-F2/report.pdf");
    }

    [Fact]
    public async Task telegram_bot_api_sends_photo_and_document_multipart_requests()
    {
        var captured = new List<(Uri Uri, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            captured.Add((req.RequestUri!, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"result":{"message_id":42}}""", Encoding.UTF8, "application/json"),
            };
        });

        var client = new TelegramBotApiClient(() => new HttpClient(handler, disposeHandler: false));
        var channel = new TelegramChannel(client);

        var photoRes = await channel.SendFileAsync(
            TelegramToken,
            "555",
            new ChannelOutboundFile("chart.png", "image/png", new MemoryStream([0x89, 0x50, 0x4E, 0x47]), "Revenue chart"),
            replyToExternalMessageId: "100",
            externalThreadId: "77",
            CancellationToken.None);

        photoRes.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        photoRes.ExternalMessageId.ShouldBe("42");

        var docRes = await channel.SendFileAsync(
            TelegramToken,
            "555",
            new ChannelOutboundFile("report.pdf", "application/pdf", new MemoryStream("%PDF-1.4"u8.ToArray()), "Monthly PDF"),
            replyToExternalMessageId: null,
            externalThreadId: null,
            CancellationToken.None);

        docRes.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        captured.Count.ShouldBe(2);
        captured[0].Uri.AbsolutePath.ShouldEndWith("/sendPhoto");
        captured[0].Body.ShouldContain("name=photo;");
        captured[0].Body.ShouldContain("chart.png");
        captured[0].Body.ShouldContain("message_thread_id");
        captured[0].Body.ShouldContain("reply_to_message_id");
        captured[1].Uri.AbsolutePath.ShouldEndWith("/sendDocument");
        captured[1].Body.ShouldContain("name=document;");
        captured[1].Body.ShouldContain("report.pdf");
    }

    [Fact]
    public async Task discord_bot_api_sends_multipart_payload_json_and_enforces_download_hosts()
    {
        var captured = new List<(Uri Uri, string? Auth, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : "";
            captured.Add((req.RequestUri!, req.Headers.Authorization?.ToString(), body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"998877","channel_id":"dm-1"}""", Encoding.UTF8, "application/json"),
            };
        });

        var api = new DiscordBotApiClient(() => new HttpClient(handler, disposeHandler: false));
        var channel = new DiscordChannel(api);

        var res = await channel.SendFileAsync(
            DiscordToken,
            "dm-1",
            new ChannelOutboundFile("chart.png", "image/png", new MemoryStream([0x89, 0x50, 0x4E, 0x47]), "Here is the chart"),
            replyToExternalMessageId: "123456789",
            externalThreadId: null,
            CancellationToken.None);

        res.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        res.ExternalMessageId.ShouldBe("998877");
        captured.Count.ShouldBe(1);
        captured[0].Uri.AbsoluteUri.ShouldBe("https://discord.com/api/v10/channels/dm-1/messages");
        captured[0].Auth.ShouldBe($"Bot {DiscordToken}");
        captured[0].Body.ShouldContain("payload_json");
        captured[0].Body.ShouldContain("files[0]");
        captured[0].Body.ShouldContain("chart.png");
        captured[0].Body.ShouldContain("123456789");

        // Download allowlist + maxBytes enforcement.
        (await api.DownloadAttachmentAsync("https://evil.example/a.png", 1024, CancellationToken.None)).ShouldBeNull();
        (await api.DownloadAttachmentAsync("http://cdn.discordapp.com/a.png", 1024, CancellationToken.None)).ShouldBeNull();
        (await api.DownloadAttachmentAsync("https://cdn.discordapp.com:8443/a.png", 1024, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task slack_api_performs_3_step_external_upload_without_leaking_bearer_to_upload_url()
    {
        var steps = new List<(string Path, string? Auth, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : "";
            steps.Add((req.RequestUri!.AbsoluteUri, req.Headers.Authorization?.ToString(), body));

            if (req.RequestUri.AbsolutePath.EndsWith("files.getUploadURLExternal", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"upload_url":"https://files.slack.com/upload/v1/abc","file_id":"F999"}""", Encoding.UTF8, "application/json"),
                };
            }

            if (req.RequestUri.AbsoluteUri == "https://files.slack.com/upload/v1/abc")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("OK - 8", Encoding.UTF8, "text/plain"),
                };
            }

            if (req.RequestUri.AbsolutePath.EndsWith("files.completeUploadExternal", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var api = new SlackApiClient(() => new HttpClient(handler, disposeHandler: false));
        var channel = new SlackChannel(api);

        var res = await channel.SendFileAsync(
            SlackBotToken,
            "D01234567",
            new ChannelOutboundFile("summary.pdf", "application/pdf", new MemoryStream("%PDF-1.4"u8.ToArray()), "Summary"),
            replyToExternalMessageId: "1733335200.000100",
            externalThreadId: "1733335100.000050",
            CancellationToken.None);

        res.Outcome.ShouldBe(ChannelSendOutcome.Sent);
        res.ExternalMessageId.ShouldBe("F999");
        steps.Count.ShouldBe(3);

        // Step 1: getUploadURLExternal with Bearer token
        steps[0].Path.ShouldBe("https://slack.com/api/files.getUploadURLExternal");
        steps[0].Auth.ShouldBe($"Bearer {SlackBotToken}");
        steps[0].Body.ShouldContain("filename=summary.pdf");
        steps[0].Body.ShouldContain("length=8");

        // Step 2: upload raw bytes to files.slack.com WITHOUT Bearer token
        steps[1].Path.ShouldBe("https://files.slack.com/upload/v1/abc");
        steps[1].Auth.ShouldBeNull();
        steps[1].Body.ShouldBe("%PDF-1.4");

        // Step 3: completeUploadExternal with Bearer token, channel_id, and thread_ts
        steps[2].Path.ShouldBe("https://slack.com/api/files.completeUploadExternal");
        steps[2].Auth.ShouldBe($"Bearer {SlackBotToken}");
        using var completeDoc = JsonDocument.Parse(steps[2].Body);
        completeDoc.RootElement.GetProperty("channel_id").GetString().ShouldBe("D01234567");
        completeDoc.RootElement.GetProperty("thread_ts").GetString().ShouldBe("1733335100.000050");
        completeDoc.RootElement.GetProperty("initial_comment").GetString().ShouldBe("Summary");
        completeDoc.RootElement.GetProperty("files")[0].GetProperty("id").GetString().ShouldBe("F999");

        // Rejects non-slack upload URLs
        SlackApiClient.IsAllowedSlackUploadUrl("https://files.slack.com/upload/v1/abc", out _).ShouldBeTrue();
        SlackApiClient.IsAllowedSlackUploadUrl("https://evil.example/upload", out _).ShouldBeFalse();
        SlackApiClient.IsAllowedSlackUploadUrl("http://files.slack.com/upload", out _).ShouldBeFalse();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
