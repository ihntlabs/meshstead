using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.Extensions.AI;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class MultimodalAttachmentTests(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
    private static readonly byte[] Mp3Bytes = [0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] PdfBytes = [.. "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n"u8];

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<HttpResponseMessage> UploadAsync(Guid person, Guid thread, byte[] bytes, string fileName, string contentType)
    {
        using var client = f.Host.Server.CreateClient();
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(fileContent, "file", fileName);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/threads/{thread}/attachments") { Content = form };
        req.Headers.Add(TestAuthHandler.HeaderName, person.ToString());
        return await client.SendAsync(req);
    }

    [Fact]
    public async Task upload_fetch_post_and_agent_turn_deliver_DataContent_end_to_end()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        // 1. Upload PNG image, MP3 audio, and text file
        using var pngResp = await UploadAsync(fam.Jeff, fam.GThread, PngBytes, "chart.png", "image/png");
        pngResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var pngView = JsonSerializer.Deserialize<UploadedAttachmentView>(await pngResp.Content.ReadAsStringAsync(), WebJson)!;
        pngView.Kind.ShouldBe(AttachmentKind.Image);
        pngView.MediaType.ShouldBe("image/png");
        pngView.FileName.ShouldBe("chart.png");
        pngView.Size.ShouldBe(PngBytes.Length);

        using var mp3Resp = await UploadAsync(fam.Jeff, fam.GThread, Mp3Bytes, "voice.mp3", "audio/mpeg");
        mp3Resp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var mp3View = JsonSerializer.Deserialize<UploadedAttachmentView>(await mp3Resp.Content.ReadAsStringAsync(), WebJson)!;
        mp3View.Kind.ShouldBe(AttachmentKind.Audio);

        // 2. Draft attachment is readable by uploader, 404 to another room member before posting
        var draftSelf = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url($"/api/threads/{fam.GThread}/attachments/{pngView.AttachmentId}"); });
        draftSelf.Status().ShouldBe(200);
        draftSelf.Context.Response.Headers.XContentTypeOptions.ToString().ShouldBe("nosniff");
        draftSelf.Context.Response.Headers.CacheControl.ToString().ShouldBe("private, no-store");
        draftSelf.Context.Response.Headers["Cross-Origin-Resource-Policy"].ToString().ShouldBe("same-origin");
        draftSelf.Context.Response.Headers.ContentSecurityPolicy.ToString().ShouldBe("sandbox; default-src 'none'");

        var draftOther = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/attachments/{pngView.AttachmentId}");
            s.IgnoreStatusCode();
        });
        draftOther.Status().ShouldBe(404);
        (await draftOther.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);

        // 3. Post message referencing attachments (and trigger @jules)
        await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var posted = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "@jules what do you see and hear?", attachmentIds = new[] { pngView.AttachmentId, mp3View.AttachmentId } })
                    .ToUrl($"/api/threads/{fam.GThread}/messages");
                s.StatusCodeShouldBe(202);
            });
            posted.ShouldNotBeNull();
        }));

        // 4. FakeChatClient received DataContent for both image and audio
        f.Model.Calls.ShouldNotBeEmpty();
        var prompt = f.Model.Calls[^1];
        var dataParts = prompt.SelectMany(m => m.Contents).OfType<DataContent>().ToList();
        dataParts.Count.ShouldBe(2);
        dataParts[0].MediaType.ShouldBe("image/png");
        dataParts[0].Data.ToArray().ShouldBe(PngBytes);
        dataParts[1].MediaType.ShouldBe("audio/mpeg");
        dataParts[1].Data.ToArray().ShouldBe(Mp3Bytes);

        // 5. Amanda (room member) can now fetch the posted attachment and see it in GET /messages
        var memberFetch = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url($"/api/threads/{fam.GThread}/attachments/{pngView.AttachmentId}"); });
        memberFetch.Status().ShouldBe(200);

        var listResp = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url($"/api/threads/{fam.GThread}/messages"); });
        var messages = JsonSerializer.Deserialize<List<MessageView>>(await listResp.ReadAsTextAsync(), WebJson)!;
        var jeffMsg = messages.First(m => m.AuthorKind == AuthorKind.Person);
        jeffMsg.Attachments.ShouldNotBeNull();
        jeffMsg.Attachments.Count.ShouldBe(2);
        jeffMsg.Attachments[0].AttachmentId.ShouldBe(pngView.AttachmentId);

        // 6. Removed member immediately loses access (identical 404)
        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff);
        var removedFetch = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/attachments/{pngView.AttachmentId}");
            s.IgnoreStatusCode();
        });
        removedFetch.Status().ShouldBe(404);
        (await removedFetch.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
    }

    [Fact]
    public async Task attachment_only_message_is_accepted_without_text()
    {
        var fam = await f.FamilyAsync();
        using var pdfResp = await UploadAsync(fam.Jeff, fam.GThread, PdfBytes, "spec.pdf", "application/pdf");
        pdfResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var pdfView = JsonSerializer.Deserialize<UploadedAttachmentView>(await pdfResp.Content.ReadAsStringAsync(), WebJson)!;

        await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "", attachmentIds = new[] { pdfView.AttachmentId } })
                    .ToUrl($"/api/threads/{fam.GThread}/messages");
                s.StatusCodeShouldBe(202);
            });
        }));

        var fetch = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url($"/api/threads/{fam.GThread}/attachments/{pdfView.AttachmentId}"); });
        fetch.Status().ShouldBe(200);
        fetch.Context.Response.Headers.ContentDisposition.ToString().ShouldStartWith("attachment;");
        fetch.Context.Response.ContentType.ShouldBe("application/pdf");
    }

    [Fact]
    public async Task rejects_disallowed_mime_spoofed_bytes_and_oversized_uploads()
    {
        var fam = await f.FamilyAsync();

        // SVG disallowed
        using var svgResp = await UploadAsync(fam.Jeff, fam.GThread, "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "bad.svg", "image/svg+xml");
        svgResp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Spoofed PNG
        using var spoofResp = await UploadAsync(fam.Jeff, fam.GThread, "<html>nope</html>"u8.ToArray(), "fake.png", "image/png");
        spoofResp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Size cap
        f.Host.Services.GetRequiredService<ArtifactSettings>().MaxUploadBytes = 10;
        using var tooBig = await UploadAsync(fam.Jeff, fam.GThread, PngBytes, "big.png", "image/png");
        tooBig.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);

        // Outsider cannot upload (404)
        using var outsiderResp = await UploadAsync(fam.Gus, fam.GThread, PngBytes, "out.png", "image/png");
        outsiderResp.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsiderResp.Content.ReadAsStringAsync()).ShouldBe(ProblemBodies.NotFound);

        // Nothing persisted in Marten
        await using var q = f.Query();
        (await q.Query<ChatAttachment>().CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task enforces_ownership_cross_thread_isolation_double_attach_and_draft_delete()
    {
        var fam = await f.FamilyAsync();

        using var jeffUpload = await UploadAsync(fam.Jeff, fam.GThread, PngBytes, "mine.png", "image/png");
        jeffUpload.StatusCode.ShouldBe(HttpStatusCode.Created);
        var jeffAtt = JsonSerializer.Deserialize<UploadedAttachmentView>(await jeffUpload.Content.ReadAsStringAsync(), WebJson)!;

        // Amanda cannot attach Jeff's draft attachment to her message
        var steal = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { text = "stealing", attachmentIds = new[] { jeffAtt.AttachmentId } })
                .ToUrl($"/api/threads/{fam.GThread}/messages");
            s.IgnoreStatusCode();
        });
        steal.Status().ShouldBe(400);

        // Amanda cannot delete Jeff's draft attachment (404)
        var otherDel = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Delete.Url($"/api/threads/{fam.GThread}/attachments/{jeffAtt.AttachmentId}");
            s.IgnoreStatusCode();
        });
        otherDel.Status().ShouldBe(404);

        // Jeff cannot attach across threads
        var crossThread = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "wrong thread", attachmentIds = new[] { jeffAtt.AttachmentId } })
                .ToUrl($"/api/threads/{fam.PJThread}/messages");
            s.IgnoreStatusCode();
        });
        crossThread.Status().ShouldBe(400);

        // Jeff deletes his draft attachment cleanly
        var del = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/threads/{fam.GThread}/attachments/{jeffAtt.AttachmentId}");
            s.StatusCodeShouldBe(204);
        });

        // Deleted draft can no longer be fetched or attached
        var fetchGone = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/attachments/{jeffAtt.AttachmentId}");
            s.IgnoreStatusCode();
        });
        fetchGone.Status().ShouldBe(404);

        // Upload + attach once, then second post attempting to re-attach fails
        using var secondUpload = await UploadAsync(fam.Jeff, fam.GThread, PngBytes, "once.png", "image/png");
        var secondAtt = JsonSerializer.Deserialize<UploadedAttachmentView>(await secondUpload.Content.ReadAsStringAsync(), WebJson)!;

        await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "first", attachmentIds = new[] { secondAtt.AttachmentId } })
                    .ToUrl($"/api/threads/{fam.GThread}/messages");
                s.StatusCodeShouldBe(202);
            });
        }));

        var reuse = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "reuse", attachmentIds = new[] { secondAtt.AttachmentId } })
                .ToUrl($"/api/threads/{fam.GThread}/messages");
            s.IgnoreStatusCode();
        });
        reuse.Status().ShouldBe(400);

        // Claimed/posted attachment can no longer be deleted (404)
        var deletePosted = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/threads/{fam.GThread}/attachments/{secondAtt.AttachmentId}");
            s.IgnoreStatusCode();
        });
        deletePosted.Status().ShouldBe(404);
    }

    [Fact]
    public async Task failed_post_with_mixed_valid_and_invalid_attachments_does_not_claim_valid_draft()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        using var upload = await UploadAsync(fam.Jeff, fam.GThread, PngBytes, "draft.png", "image/png");
        upload.StatusCode.ShouldBe(HttpStatusCode.Created);
        var draft = JsonSerializer.Deserialize<UploadedAttachmentView>(await upload.Content.ReadAsStringAsync(), WebJson)!;

        // Posting [validId, nonexistentId] must return 400 and leave validId unclaimed.
        var badPost = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "mixed", attachmentIds = new[] { draft.AttachmentId, ArtifactIds.New() } })
                .ToUrl($"/api/threads/{fam.GThread}/messages");
            s.IgnoreStatusCode();
        });
        badPost.Status().ShouldBe(400);

        await using (var q = f.Query())
        {
            var persisted = await q.LoadAsync<ChatAttachment>(draft.AttachmentId);
            persisted.ShouldNotBeNull();
            persisted.MessageId.ShouldBeNull();
        }

        // The unclaimed draft can still be posted cleanly afterward.
        await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new { text = "valid now", attachmentIds = new[] { draft.AttachmentId } })
                    .ToUrl($"/api/threads/{fam.GThread}/messages");
                s.StatusCodeShouldBe(202);
            });
        }));

        await using (var q = f.Query())
        {
            var persisted = await q.LoadAsync<ChatAttachment>(draft.AttachmentId);
            persisted.ShouldNotBeNull();
            persisted.MessageId.ShouldNotBeNull();
        }
    }
}
