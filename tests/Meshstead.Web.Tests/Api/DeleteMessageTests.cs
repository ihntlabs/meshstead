using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Meshstead.Rooms;
using Meshstead.Web.Chat;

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

    private sealed record PostAccepted(Guid MessageId);
    private sealed record UploadedAtt(string AttachmentId);
}
