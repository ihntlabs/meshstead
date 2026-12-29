using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Marten;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class EditMessageTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> PostPersonMessageAsync(Guid person, Guid threadId, string text, string[]? attachmentIds = null)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Json(new { text, attachmentIds }).ToUrl($"/api/threads/{threadId}/messages");
            s.StatusCodeShouldBe(202);
        });
        return (await res.ReadAsJsonAsync<PostAccepted>())!.MessageId;
    }

    private Task<IScenarioResult> EditAsync(Guid person, Guid threadId, Guid messageId, string? text, int expect = 200) =>
        f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(new { text }).ToUrl($"/api/threads/{threadId}/messages/{messageId}");
            s.StatusCodeShouldBe(expect);
        });

    [Fact]
    public async Task author_can_edit_own_message_and_broadcasts_live_without_triggering_agent()
    {
        var fam = await f.FamilyAsync();
        var messageId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "Original text");

        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);
        await amandaHub.JoinAsync(fam.GThread);

        var res = await EditAsync(fam.Jeff, fam.GThread, messageId, "  Updated text  ");
        var body = (await res.ReadAsJsonAsync<EditMessageResult>())!;
        body.MessageId.ShouldBe(messageId);
        body.Text.ShouldBe("Updated text");
        body.EditedAt.ShouldNotBeNull();

        var live = await amandaHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageEdited && p.GetProperty("messageId").GetGuid() == messageId);
        live.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);
        live.GetProperty("text").GetString().ShouldBe("Updated text");
        live.GetProperty("editedAt").GetString().ShouldNotBeNullOrWhiteSpace();

        var messages = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/messages");
        })).ReadAsJson<List<MessageView>>()!;
        var stored = messages.Single(m => m.MessageId == messageId);
        stored.Text.ShouldBe("Updated text");
        stored.EditedAt.ShouldNotBeNull();

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<MessageEdited>().ShouldHaveSingleItem().Text.ShouldBe("Updated text");
        // Only the initial post (if any) ran; editing never queues a turn.
        events.OfType<TurnQueued>().ShouldBeEmpty();
    }

    [Fact]
    public async Task editing_to_same_text_is_a_noop_without_appending_event()
    {
        var fam = await f.FamilyAsync();
        var messageId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "Same text");

        await EditAsync(fam.Jeff, fam.GThread, messageId, "  Same text  ");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<MessageEdited>().ShouldBeEmpty();
    }

    [Fact]
    public async Task edit_refuses_other_member_outsider_blank_long_and_archived_room()
    {
        var fam = await f.FamilyAsync();
        var messageId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "Hello");

        // Another room member cannot edit Jeff's message (403).
        await EditAsync(fam.Amanda, fam.GThread, messageId, "Hijack", expect: 403);

        // Outsider gets 404.
        await EditAsync(fam.Gus, fam.GThread, messageId, "Outsider", expect: 404);

        // Blank or >64k chars gets 400.
        await EditAsync(fam.Jeff, fam.GThread, messageId, "   ", expect: 400);
        await EditAsync(fam.Jeff, fam.GThread, messageId, new string('a', 64_001), expect: 400);

        // Archived room gets 409.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/archive");
            s.StatusCodeShouldBe(204);
        });
        await EditAsync(fam.Jeff, fam.GThread, messageId, "After archive", expect: 409);
    }

    [Fact]
    public async Task editing_masks_posted_and_superseded_edits_updates_delivery_preview_and_preserves_latest_text_and_attachments_across_rebuild()
    {
        const string PushEndpoint = "https://fcm.googleapis.com/fcm/send/edit-redaction-device";
        const string DummyP256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8";
        const string DummyAuth = "tBHItJI5svbpez7KI4CCXg";

        var fam = await f.FamilyAsync();

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            if (await users.FindByIdAsync(fam.Amanda.ToString()) is null)
            {
                var user = new MeshsteadUser { Id = fam.Amanda, PersonId = fam.Amanda, UserName = "amanda-edit-redact" };
                (await users.CreateAsync(user, "correct horse battery")).Succeeded.ShouldBeTrue();
            }
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { endpoint = PushEndpoint, p256dh = DummyP256dh, auth = DummyAuth, label = "Amanda Phone" })
                .ToUrl("/api/me/push/devices");
            s.StatusCodeShouldBe(200);
        });

        var uploaded = await UploadTextAttachmentAsync(fam.Jeff, fam.GThread);

        Guid messageId = Guid.Empty;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                messageId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "DraftSecretV0", [uploaded.AttachmentId]);
            }));

        await using (var query = f.Host.DocumentStore().QuerySession())
        {
            var initialDelivery = await query.Query<Meshstead.Delivery.Delivery>()
                .Where(d => d.ThreadId == fam.GThread && d.MessageId == messageId)
                .ToListAsync();
            initialDelivery.ShouldHaveSingleItem().Body.ShouldBe("DraftSecretV0");
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await EditAsync(fam.Jeff, fam.GThread, messageId, "DraftSecretV1");
            }));

        DateTimeOffset? finalEditedAt = null;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                var res = await EditAsync(fam.Jeff, fam.GThread, messageId, "FinalPublicV2");
                finalEditedAt = (await res.ReadAsJsonAsync<EditMessageResult>())!.EditedAt;
            }));

        var rawRows = await ReadRawStreamEventsAsync(fam.GThread);
        foreach (var row in rawRows)
        {
            row.DataJson.ShouldNotContain("DraftSecretV0");
            row.DataJson.ShouldNotContain("DraftSecretV1");
        }

        var editRows = rawRows.Where(r => r.Type == "message_edited").ToList();
        editRows.Count.ShouldBe(2);
        editRows[1].DataJson.ShouldContain("FinalPublicV2");

        await using (var query = f.Host.DocumentStore().QuerySession())
        {
            var patchedDelivery = await query.Query<Meshstead.Delivery.Delivery>()
                .Where(d => d.ThreadId == fam.GThread && d.MessageId == messageId)
                .ToListAsync();
            patchedDelivery.ShouldHaveSingleItem().Body.ShouldBe("FinalPublicV2");
        }

        var rawDeliveryJson = await ReadRawDeliveryBodiesAsync(fam.GThread);
        rawDeliveryJson.ShouldHaveSingleItem();
        rawDeliveryJson[0].ShouldNotContain("DraftSecret");
        rawDeliveryJson[0].ShouldContain("FinalPublicV2");

        using (var daemon = await f.Host.DocumentStore().BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync<MessageRecordProjection>(CancellationToken.None);
            await daemon.RebuildProjectionAsync<ConversationThread>(CancellationToken.None);
        }

        await using (var query = f.Host.DocumentStore().QuerySession())
        {
            var rebuilt = await query.LoadAsync<MessageRecord>(messageId);
            rebuilt.ShouldNotBeNull();
            rebuilt.Text.ShouldBe("FinalPublicV2");
            rebuilt.EditedAt.ShouldNotBeNull();
            rebuilt.EditedAt.Value.ToUnixTimeMilliseconds().ShouldBe(finalEditedAt!.Value.ToUnixTimeMilliseconds());
            rebuilt.Attachments.ShouldNotBeNull();
            rebuilt.Attachments.ShouldHaveSingleItem().AttachmentId.ShouldBe(uploaded.AttachmentId);

            var rebuiltThread = await query.LoadAsync<ConversationThread>(fam.GThread);
            rebuiltThread.ShouldNotBeNull();
            rebuiltThread.LastMessageId.ShouldBe(messageId);
        }

        // Re-delivering RedactMessage is idempotent and leaves events and projections intact.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new RedactMessage(fam.GThread, messageId));

        var rawAfterReplay = await ReadRawStreamEventsAsync(fam.GThread);
        rawAfterReplay.ShouldBe(rawRows);
    }

    private async Task<UploadedAtt> UploadTextAttachmentAsync(Guid person, Guid threadId)
    {
        using var client = f.Host.Server.CreateClient();
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes("attachment body"));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain");
        form.Add(content, "file", "note.txt");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/threads/{threadId}/attachments") { Content = form };
        req.Headers.Add(TestAuthHandler.HeaderName, person.ToString());
        using var resp = await client.SendAsync(req);
        resp.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await resp.Content.ReadFromJsonAsync<UploadedAtt>())!;
    }

    private async Task<List<(string Type, string DataJson)>> ReadRawStreamEventsAsync(Guid streamId)
    {
        var schema = f.Host.DocumentStore().Options.Events.DatabaseSchemaName;
        var rows = new List<(string Type, string DataJson)>();
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"SELECT type, data::text FROM {schema}.mt_events WHERE stream_id = @s ORDER BY version",
            connection);
        cmd.Parameters.AddWithValue("s", streamId);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }

    private async Task<List<string>> ReadRawDeliveryBodiesAsync(Guid threadId)
    {
        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
        var rows = new List<string>();
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"SELECT data::text FROM {schema}.mt_doc_delivery WHERE CAST(data ->> 'ThreadId' AS uuid) = @t",
            connection);
        cmd.Parameters.AddWithValue("t", threadId);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(0));
        return rows;
    }

    private sealed record PostAccepted(Guid MessageId);
    private sealed record UploadedAtt(string AttachmentId);
}
