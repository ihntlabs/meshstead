using Meshstead.Rooms;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class EditMessageTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> PostPersonMessageAsync(Guid person, Guid threadId, string text)
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Json(new { text }).ToUrl($"/api/threads/{threadId}/messages");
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

    private sealed record PostAccepted(Guid MessageId);
}
