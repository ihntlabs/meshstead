using Marten;
using Meshstead.Artifacts;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Web.Channels;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Channels;

[Collection("meshstead")]
public sealed class ChannelMediaTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string TelegramToken = "123456789:SECRET_TELEGRAM_MEDIA_TOKEN_01";
    private const string DiscordToken = "MTIzNDU2Nzg5MDEyMzQ1Njc4.Gabcde.xyz1234567890abcdefghijklmnop";
    private const string SlackBotToken = "xoxb-1234567890-1234567890123-AbCdEfGhIjKlMnOpQrStUvWx";
    private const string SlackAppToken = "xapp-1-A0123456789-0123456789012-abcdef0123456789abcdef0123456789";

    private static readonly byte[] ValidPngBytes =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];

    private static readonly byte[] ValidPdfBytes = "%PDF-1.4\n1 0 obj\n<<>>\nendobj\n%%EOF\n"u8.ToArray();

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IChannelInboundSink Sink => f.Host.Services.GetRequiredService<IChannelInboundSink>();

    [Fact]
    public async Task inbound_captionless_telegram_photo_and_pdf_persist_attachments_and_trigger_turn()
    {
        var fam = await f.FamilyAsync();
        await ConfigureTelegramAsync(fam.Jeff);
        await LinkChannelAsync(fam.Amanda, TelegramChannel.Id, "tg-user-1", "tg-space-1");
        f.Telegram.Reset();

        f.Telegram.Files["photo-file-1"] = ValidPngBytes;
        f.Telegram.Files["pdf-file-1"] = ValidPdfBytes;
        f.Model.Script(new FakeStep(Text: "Got your whiteboard and PDF!"));

        var inbound = new ChannelInboundMessage(
            TelegramChannel.Id,
            "tg-user-1",
            "@amanda",
            "tg-space-1",
            IsDirectMessage: true,
            "tg-msg-100",
            null,
            Text: "",
            f.Clock.GetUtcNow(),
            Attachments:
            [
                new ChannelInboundAttachment("image", "photo-file-1", "whiteboard.png", "image/png", ValidPngBytes.Length),
                new ChannelInboundAttachment("file", "pdf-file-1", "brief.pdf", "application/pdf", ValidPdfBytes.Length),
            ]);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ => await Sink.HandleMessageAsync(inbound, CancellationToken.None)));

        await using var q = f.Query();
        var attachments = await q.Query<ChatAttachment>().OrderBy(a => a.FileName).ToListAsync();
        attachments.Count.ShouldBe(2);
        attachments.ShouldAllBe(a => a.MessageId != null && a.UploadedBy == fam.Amanda);
        attachments.Select(a => a.MediaType).OrderBy(x => x).ShouldBe(["application/pdf", "image/png"]);

        var msgId = attachments[0].MessageId!.Value;
        var msg = await q.LoadAsync<MessageRecord>(msgId);
        msg.ShouldNotBeNull();
        msg.Text.ShouldBe("");
        msg.Attachments.ShouldNotBeNull();
        msg.Attachments!.Count.ShouldBe(2);
        msg.Attachments.Select(a => a.AttachmentId).OrderBy(x => x)
            .ShouldBe(attachments.Select(a => a.Id).OrderBy(x => x));

        // Bytes are readable and seekable in the artifact file store.
        var fileStore = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        foreach (var att in attachments)
        {
            await using var read = await fileStore.OpenReadAsync(att.ThreadId, att.Id, CancellationToken.None);
            read.ShouldNotBeNull();
            read.CanSeek.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task inbound_rejected_attachment_with_empty_text_deletes_file_and_replies_politely()
    {
        var fam = await f.FamilyAsync();
        await ConfigureTelegramAsync(fam.Jeff);
        await LinkChannelAsync(fam.Amanda, TelegramChannel.Id, "tg-user-2", "tg-space-2");
        f.Telegram.Reset();

        // Spoofed PNG containing HTML script bytes — ChatAttachmentPolicy must reject it.
        var spoofed = "<html><script>alert(1)</script></html>"u8.ToArray();
        f.Telegram.Files["bad-photo-1"] = spoofed;

        var inbound = new ChannelInboundMessage(
            TelegramChannel.Id,
            "tg-user-2",
            "@amanda",
            "tg-space-2",
            IsDirectMessage: true,
            "tg-msg-200",
            null,
            Text: "",
            f.Clock.GetUtcNow(),
            Attachments:
            [
                new ChannelInboundAttachment("image", "bad-photo-1", "spoof.png", "image/png", spoofed.Length),
            ]);

        await Sink.HandleMessageAsync(inbound, CancellationToken.None);

        await using var q = f.Query();
        (await q.Query<ChatAttachment>().ToListAsync()).ShouldBeEmpty();
        f.Telegram.Sent.ShouldContain(m => m.ChatId == "tg-space-2" && m.HtmlText.Contains("could not be uploaded"));
    }

    [Fact]
    public async Task inbound_discord_and_slack_media_attachments_ingest_cleanly()
    {
        var fam = await f.FamilyAsync();

        // Discord
        await ConfigureDiscordAsync(fam.Jeff);
        await LinkChannelAsync(fam.Amanda, DiscordChannel.Id, "dc-user-1", "dc-space-1");
        f.Discord.Reset();
        const string discordUrl = "https://cdn.discordapp.com/attachments/1/2/receipt.pdf";
        f.Discord.Files[discordUrl] = ValidPdfBytes;
        f.Model.Script(new FakeStep(Text: "Receipt received."));

        var discordMsg = new ChannelInboundMessage(
            DiscordChannel.Id,
            "dc-user-1",
            "@amanda",
            "dc-space-1",
            IsDirectMessage: true,
            "dc-msg-1",
            null,
            "Check this PDF",
            f.Clock.GetUtcNow(),
            Attachments: [new ChannelInboundAttachment("file", discordUrl, "receipt.pdf", "application/pdf", ValidPdfBytes.Length)]);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ => await Sink.HandleMessageAsync(discordMsg, CancellationToken.None)));

        // Slack
        await ConfigureSlackAsync(fam.Jeff);
        await LinkChannelAsync(fam.Amanda, SlackChannel.Id, "U_AMANDA", "D_AMANDA");
        f.Slack.Reset();
        const string slackUrl = "https://files.slack.com/files-pri/T1-F1/download/photo.png";
        f.Slack.Files[slackUrl] = ValidPngBytes;
        f.Model.Script(new FakeStep(Text: "Photo received."));

        var slackMsg = new ChannelInboundMessage(
            SlackChannel.Id,
            "U_AMANDA",
            "Amanda",
            "D_AMANDA",
            IsDirectMessage: true,
            "1733335200.000100",
            null,
            "",
            f.Clock.GetUtcNow(),
            Attachments: [new ChannelInboundAttachment("image", slackUrl, "photo.png", "image/png", ValidPngBytes.Length)]);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ => await Sink.HandleMessageAsync(slackMsg, CancellationToken.None)));

        await using var q = f.Query();
        var all = await q.Query<ChatAttachment>().ToListAsync();
        all.Count.ShouldBe(2);
        all.ShouldContain(a => a.FileName == "receipt.pdf" && a.MediaType == "application/pdf" && a.MessageId != null);
        all.ShouldContain(a => a.FileName == "photo.png" && a.MediaType == "image/png" && a.MessageId != null);
    }

    [Fact]
    public async Task outbound_agent_reply_sends_only_visible_turn_artifacts_to_telegram_discord_and_slack()
    {
        var fam = await f.FamilyAsync();

        await ConfigureTelegramAsync(fam.Jeff);
        await ConfigureDiscordAsync(fam.Jeff);
        await ConfigureSlackAsync(fam.Jeff);
        await LinkChannelAsync(fam.Amanda, TelegramChannel.Id, "tg-out-1", "tg-out-space");
        await LinkChannelAsync(fam.Amanda, DiscordChannel.Id, "dc-out-1", "dc-out-space");
        await LinkChannelAsync(fam.Amanda, SlackChannel.Id, "U_OUT_1", "D_OUT_SPACE");
        f.Telegram.Reset();
        f.Discord.Reset();
        f.Slack.Reset();

        var roomId = fam.G;
        var threadId = fam.GThread;
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<Room>(roomId))!.OrgId;
        var turnId = Guid.NewGuid();
        var replyMsgId = Guid.NewGuid();
        var visibleImgId = ArtifactIds.New();
        var visiblePdfId = ArtifactIds.New();
        var privateJeffId = ArtifactIds.New();

        var fileStore = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        var storedImg = (await fileStore.WriteAsync(threadId, visibleImgId, new MemoryStream(ValidPngBytes), 1024 * 1024, CancellationToken.None))!;
        var storedPdf = (await fileStore.WriteAsync(threadId, visiblePdfId, new MemoryStream(ValidPdfBytes), 1024 * 1024, CancellationToken.None))!;
        var storedJeff = (await fileStore.WriteAsync(threadId, privateJeffId, new MemoryStream(ValidPngBytes), 1024 * 1024, CancellationToken.None))!;

        var now = f.Clock.GetUtcNow();
        var roomScope = Scope.Room(new RoomId(roomId)).ToString();
        var jeffOnlyScope = Scope.Person(new PersonId(fam.Jeff)).ToString();

        var imgData = new FilePartData(visibleImgId, "Revenue Chart", "image/png", storedImg.Size, storedImg.Sha256, FileDisplay.Image, Source: false, FileProvenance.GeneratedBy("image_generate"), "png").ToJson();
        var pdfData = new FilePartData(visiblePdfId, "Quarterly Report", "application/octet-stream", storedPdf.Size, storedPdf.Sha256, FileDisplay.Download, Source: false, FileProvenance.FromTool("file_export"), "pdf").ToJson();
        var hiddenData = new FilePartData(privateJeffId, "Jeff Secret", "image/png", storedJeff.Size, storedJeff.Sha256, FileDisplay.Image, Source: false, FileProvenance.GeneratedBy("image_generate"), "png").ToJson();

        var jobId = Guid.NewGuid();
        var job = new Meshstead.Jobs.Job
        {
            Id = jobId,
            OrgId = orgId,
            Owner = fam.Amanda,
            Agent = "jules",
            Name = "Daily Chart",
            Instruction = "Generate chart",
            TimeZone = "UTC",
            State = Meshstead.Jobs.JobState.On,
            Notify = true,
        };

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(job);
            session.Events.Append(threadId,
                new TurnPartAdded(turnId, 1, visibleImgId, TurnPartKinds.File, TurnPartKinds.FileVersion, "c1", "chart", imgData, roomScope, now),
                new TurnPartAdded(turnId, 1, visiblePdfId, TurnPartKinds.File, TurnPartKinds.FileVersion, "c2", "pdf", pdfData, roomScope, now),
                new TurnPartAdded(turnId, 1, privateJeffId, TurnPartKinds.File, TurnPartKinds.FileVersion, "c3", "secret", hiddenData, jeffOnlyScope, now),
                new MessagePosted(replyMsgId, threadId, roomId, orgId, AuthorKind.Agent, "jules", "Here are your files!", roomScope, now, turnId));
            await session.SaveChangesAsync();
        }

        // 1. JobPost fans out visible turn artifacts to all linked channels (Telegram, Discord, Slack)
        //    while withholding Jeff's private artifact via ChatArtifactStore.ListForViewerAsync.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new RequestDelivery(
                orgId,
                fam.Amanda,
                roomId,
                threadId,
                $"job:{replyMsgId:N}",
                DeliveryKind.JobPost,
                MessageId: replyMsgId,
                TurnId: turnId,
                JobId: jobId));

        f.Telegram.SentFiles.Count.ShouldBe(2);
        f.Telegram.SentFiles.Select(x => x.FileName).ShouldBe(["Revenue Chart.png", "Quarterly Report.pdf"]);
        f.Telegram.SentFiles[0].Bytes.ShouldBe(ValidPngBytes);
        f.Telegram.SentFiles[1].Bytes.ShouldBe(ValidPdfBytes);

        f.Discord.SentFiles.Count.ShouldBe(2);
        f.Discord.SentFiles.Select(x => x.FileName).ShouldBe(["Revenue Chart.png", "Quarterly Report.pdf"]);

        f.Slack.SentFiles.Count.ShouldBe(2);
        f.Slack.SentFiles.Select(x => x.FileName).ShouldBe(["Revenue Chart.png", "Quarterly Report.pdf"]);

        // 2. Channel-initiated AgentReply delivers visible turn artifacts to the active inbound channel.
        f.Telegram.Reset();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var tgAcct = (await session.LoadAsync<ChannelAccount>(ChannelIds.AccountId(TelegramChannel.Id, "tg-out-1")))!;
            tgAcct.LastInboundThreadId = threadId;
            tgAcct.LastInboundAt = now;
            session.Store(tgAcct);
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new RequestDelivery(
                orgId,
                fam.Amanda,
                roomId,
                threadId,
                $"msg:{replyMsgId:N}",
                DeliveryKind.AgentReply,
                MessageId: replyMsgId,
                TurnId: turnId));

        f.Telegram.SentFiles.Count.ShouldBe(2);
        f.Telegram.SentFiles.Select(x => x.FileName).ShouldBe(["Revenue Chart.png", "Quarterly Report.pdf"]);
    }

    private async Task ConfigureTelegramAsync(Guid adminId)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Put.Json(new { enabled = true, botToken = TelegramToken }).ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(204);
        });
    }

    private async Task ConfigureDiscordAsync(Guid adminId)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Put.Json(new { enabled = true, botToken = DiscordToken }).ToUrl("/api/admin/channels/discord");
            s.StatusCodeShouldBe(204);
        });
    }

    private async Task ConfigureSlackAsync(Guid adminId)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Put.Json(new { enabled = true, botToken = SlackBotToken, appToken = SlackAppToken }).ToUrl("/api/admin/channels/slack");
            s.StatusCodeShouldBe(204);
        });
    }

    private async Task LinkChannelAsync(Guid personId, string channelId, string externalUserId, string externalSpaceId)
    {
        var resp = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Url($"/api/me/channels/{channelId}/link-code");
            s.StatusCodeShouldBe(200);
        });
        var code = (await resp.ReadAsJsonAsync<LinkCodeView>())!;

        await Sink.HandleMessageAsync(
            new ChannelInboundMessage(
                channelId,
                externalUserId,
                "Amanda",
                externalSpaceId,
                IsDirectMessage: true,
                $"link-{channelId}-{externalUserId}",
                null,
                $"/link {code.Code}",
                f.Clock.GetUtcNow()),
            CancellationToken.None);
    }
}
