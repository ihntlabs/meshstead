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
public class DeleteMessageTests(MeshsteadFixture f) : IAsyncLifetime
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

    private Task DeleteAsync(Guid person, Guid threadId, Guid messageId, int expect = 204) =>
        f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Delete.Url($"/api/threads/{threadId}/messages/{messageId}");
            s.StatusCodeShouldBe(expect);
        });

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

    [Fact]
    public async Task author_can_delete_own_message_and_broadcasts_live()
    {
        var fam = await f.FamilyAsync();
        var messageId = await PostPersonMessageAsync(fam.Amanda, fam.GThread, "Oops, wrong message");

        await using var jeffHub = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeffHub.JoinAsync(fam.GThread);

        await DeleteAsync(fam.Amanda, fam.GThread, messageId);

        var live = await jeffHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageDeleted && p.GetProperty("messageId").GetGuid() == messageId);
        live.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);

        var messages = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/messages");
        })).ReadAsJson<List<MessageView>>()!;
        messages.ShouldNotContain(m => m.MessageId == messageId);

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<MessageDeleted>().ShouldHaveSingleItem().DeletedBy.ShouldBe(fam.Amanda);
    }

    [Fact]
    public async Task admin_can_delete_other_members_message_and_agent_reply()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "Agent reply here";

        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);
        await amandaHub.JoinAsync(fam.GThread);

        var amandaMsgId = await PostPersonMessageAsync(fam.Amanda, fam.GThread, "@jules say hi");
        await amandaHub.WaitForAsync((name, _) => name == "turnCompleted");

        var messagesBefore = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/messages");
        })).ReadAsJson<List<MessageView>>()!;
        var agentMsg = messagesBefore.Single(m => m.AuthorKind == AuthorKind.Agent);

        // Non-admin Amanda cannot delete an agent reply (403).
        await DeleteAsync(fam.Amanda, fam.GThread, agentMsg.MessageId, expect: 403);

        // Admin Jeff can delete both Amanda's message and the agent's reply.
        await DeleteAsync(fam.Jeff, fam.GThread, amandaMsgId);
        await amandaHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageDeleted && p.GetProperty("messageId").GetGuid() == amandaMsgId);

        await DeleteAsync(fam.Jeff, fam.GThread, agentMsg.MessageId);
        await amandaHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageDeleted && p.GetProperty("messageId").GetGuid() == agentMsg.MessageId);

        var messagesAfter = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/messages");
        })).ReadAsJson<List<MessageView>>()!;
        messagesAfter.ShouldBeEmpty();
    }

    [Fact]
    public async Task delete_refuses_non_author_member_outsider_unknown_and_archived_and_cleans_attachments()
    {
        var fam = await f.FamilyAsync();
        var att = await UploadTextAttachmentAsync(fam.Jeff, fam.GThread);
        var jeffMsgId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "With file", [att.AttachmentId]);

        // Non-admin room member cannot delete Jeff's message (403).
        await DeleteAsync(fam.Amanda, fam.GThread, jeffMsgId, expect: 403);

        // Outsider gets 404.
        await DeleteAsync(fam.Gus, fam.GThread, jeffMsgId, expect: 404);

        // Unknown message gets 404.
        await DeleteAsync(fam.Jeff, fam.GThread, Guid.NewGuid(), expect: 404);

        // Deleting Jeff's message removes both the message and its attachment.
        await DeleteAsync(fam.Jeff, fam.GThread, jeffMsgId);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/attachments/{att.AttachmentId}");
            s.StatusCodeShouldBe(404);
        });

        // Archived room gets 409.
        var amandaMsgId = await PostPersonMessageAsync(fam.Amanda, fam.GThread, "Before archive");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/archive");
            s.StatusCodeShouldBe(204);
        });
        await DeleteAsync(fam.Amanda, fam.GThread, amandaMsgId, expect: 409);
    }

    [Fact]
    public async Task deleting_message_masks_posted_and_edited_events_removes_deliveries_rebuilds_cleanly_and_is_idempotent()
    {
        const string PushEndpoint = "https://fcm.googleapis.com/fcm/send/delete-redaction-device";
        const string DummyP256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8";
        const string DummyAuth = "tBHItJI5svbpez7KI4CCXg";

        var fam = await f.FamilyAsync();

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            if (await users.FindByIdAsync(fam.Jeff.ToString()) is null)
            {
                var user = new MeshsteadUser { Id = fam.Jeff, PersonId = fam.Jeff, UserName = "jeff-del-redact" };
                (await users.CreateAsync(user, "correct horse battery")).Succeeded.ShouldBeTrue();
            }
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { endpoint = PushEndpoint, p256dh = DummyP256dh, auth = DummyAuth, label = "Jeff Phone" })
                .ToUrl("/api/me/push/devices");
            s.StatusCodeShouldBe(200);
        });

        Guid messageId = Guid.Empty;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                messageId = await PostPersonMessageAsync(fam.Amanda, fam.GThread, "TopSecretBeforeDelete");
            }));

        await using (var query = f.Host.DocumentStore().QuerySession())
        {
            var deliveriesBefore = await query.Query<Meshstead.Delivery.Delivery>()
                .Where(d => d.ThreadId == fam.GThread && d.MessageId == messageId)
                .ToListAsync();
            deliveriesBefore.ShouldHaveSingleItem().Body.ShouldContain("TopSecretBeforeDelete");
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Amanda);
                    s.Put.Json(new { text = "TopSecretEdit1" }).ToUrl($"/api/threads/{fam.GThread}/messages/{messageId}");
                    s.StatusCodeShouldBe(200);
                });
            }));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await DeleteAsync(fam.Amanda, fam.GThread, messageId);
            }));

        var rawRows = await ReadRawStreamEventsAsync(fam.GThread);
        rawRows.ShouldContain(r => r.Type == "message_posted");
        rawRows.ShouldContain(r => r.Type == "message_edited");
        rawRows.ShouldContain(r => r.Type == "message_deleted");
        foreach (var row in rawRows)
        {
            row.DataJson.ShouldNotContain("TopSecretBeforeDelete");
            row.DataJson.ShouldNotContain("TopSecretEdit1");
        }

        await using (var query = f.Host.DocumentStore().QuerySession())
        {
            var deliveriesAfter = await query.Query<Meshstead.Delivery.Delivery>()
                .Where(d => d.ThreadId == fam.GThread && d.MessageId == messageId)
                .ToListAsync();
            deliveriesAfter.ShouldBeEmpty();
        }

        using (var daemon = await f.Host.DocumentStore().BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync<MessageRecordProjection>(CancellationToken.None);
            await daemon.RebuildProjectionAsync<ConversationThread>(CancellationToken.None);
        }

        await using (var query = f.Host.DocumentStore().QuerySession())
        {
            (await query.LoadAsync<MessageRecord>(messageId)).ShouldBeNull();
            var rebuiltThread = await query.LoadAsync<ConversationThread>(fam.GThread);
            rebuiltThread.ShouldNotBeNull();
            rebuiltThread.LastMessageId.ShouldBe(messageId);
        }

        // Re-delivering RedactMessage is a safe, idempotent no-op.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new RedactMessage(fam.GThread, messageId));

        var rawAfterReplay = await ReadRawStreamEventsAsync(fam.GThread);
        rawAfterReplay.ShouldBe(rawRows);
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

    private sealed record PostAccepted(Guid MessageId);
    private sealed record UploadedAtt(string AttachmentId);
}
