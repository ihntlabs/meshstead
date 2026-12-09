using System.Text.Json;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class MessageReactionTests(MeshsteadFixture f) : IAsyncLifetime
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

    private Task<IScenarioResult> AddReactionAsync(Guid person, Guid threadId, Guid messageId, string? emoji, int expect = 200) =>
        f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(new { emoji }).ToUrl($"/api/threads/{threadId}/messages/{messageId}/reactions");
            s.StatusCodeShouldBe(expect);
        });

    private Task<IScenarioResult> RemoveReactionAsync(Guid person, Guid threadId, Guid messageId, string? emoji, int expect = 200) =>
        f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            var qs = emoji is null ? "" : $"?emoji={Uri.EscapeDataString(emoji)}";
            s.Delete.Url($"/api/threads/{threadId}/messages/{messageId}/reactions{qs}");
            s.StatusCodeShouldBe(expect);
        });

    [Fact]
    public async Task member_can_add_and_remove_reactions_on_own_other_and_agent_messages_with_live_broadcast()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "Agent reply";

        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);
        await amandaHub.JoinAsync(fam.GThread);

        var jeffMsgId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "@jules hi");
        await amandaHub.WaitForAsync((name, _) => name == "turnCompleted");

        var messages = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/messages");
        })).ReadAsJson<List<MessageView>>()!;
        var agentMsgId = messages.Single(m => m.AuthorKind == AuthorKind.Agent).MessageId;

        // Jeff reacts with bare heart -> canonicalized to ❤️; Amanda reacts on Jeff's message and agent's message.
        var r1 = await (await AddReactionAsync(fam.Jeff, fam.GThread, jeffMsgId, "\u2764"))
            .ReadAsJsonAsync<MessageReactionsResult>();
        r1!.MessageId.ShouldBe(jeffMsgId);
        r1.ThreadId.ShouldBe(fam.GThread);
        r1.Reactions.ShouldHaveSingleItem().Emoji.ShouldBe("❤️");

        var live1 = await amandaHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageReactionsChanged && p.GetProperty("messageId").GetGuid() == jeffMsgId);
        live1.GetProperty("reactions").GetArrayLength().ShouldBe(1);
        live1.GetProperty("reactions")[0].GetProperty("emoji").GetString().ShouldBe("❤️");

        var r2 = await (await AddReactionAsync(fam.Amanda, fam.GThread, jeffMsgId, "👍"))
            .ReadAsJsonAsync<MessageReactionsResult>();
        r2!.Reactions.Count.ShouldBe(2);

        // Agent message reaction.
        var r3 = await (await AddReactionAsync(fam.Amanda, fam.GThread, agentMsgId, "🔥"))
            .ReadAsJsonAsync<MessageReactionsResult>();
        r3!.Reactions.ShouldHaveSingleItem().Emoji.ShouldBe("🔥");

        // Remove Jeff's reaction.
        var r4 = await (await RemoveReactionAsync(fam.Jeff, fam.GThread, jeffMsgId, "❤️"))
            .ReadAsJsonAsync<MessageReactionsResult>();
        r4!.Reactions.ShouldHaveSingleItem().Emoji.ShouldBe("👍");

        var liveRemove = await amandaHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageReactionsChanged
            && p.GetProperty("messageId").GetGuid() == jeffMsgId
            && p.GetProperty("reactions").GetArrayLength() == 1
            && p.GetProperty("reactions")[0].GetProperty("emoji").GetString() == "👍");
        liveRemove.GetProperty("reactions")[0].GetProperty("emoji").GetString().ShouldBe("👍");

        // ReadMessages returns Reactions.
        var afterMessages = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/messages");
        })).ReadAsJson<List<MessageView>>()!;
        afterMessages.Single(m => m.MessageId == jeffMsgId).Reactions!.ShouldHaveSingleItem().Emoji.ShouldBe("👍");
        afterMessages.Single(m => m.MessageId == agentMsgId).Reactions!.ShouldHaveSingleItem().Emoji.ShouldBe("🔥");

        // Reactions never queue turns.
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnQueued>().Count().ShouldBe(1); // Only the initial @jules post.
    }

    [Fact]
    public async Task add_and_remove_reactions_are_idempotent_noops()
    {
        var fam = await f.FamilyAsync();
        var msgId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "Hello");

        await AddReactionAsync(fam.Jeff, fam.GThread, msgId, "👍");
        await AddReactionAsync(fam.Jeff, fam.GThread, msgId, "👍");

        await RemoveReactionAsync(fam.Jeff, fam.GThread, msgId, "🔥"); // not present
        await RemoveReactionAsync(fam.Jeff, fam.GThread, msgId, "👍");
        await RemoveReactionAsync(fam.Jeff, fam.GThread, msgId, "👍");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<MessageReactionAdded>().ShouldHaveSingleItem();
        events.OfType<MessageReactionRemoved>().ShouldHaveSingleItem();
        events.OfType<TurnQueued>().ShouldBeEmpty();
    }

    [Fact]
    public async Task refuses_outsider_invalid_emoji_cap_exceeded_and_archived_room()
    {
        var fam = await f.FamilyAsync();
        var msgId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "Hello");

        // Outsider gets 404.
        await AddReactionAsync(fam.Gus, fam.GThread, msgId, "👍", expect: 404);
        await RemoveReactionAsync(fam.Gus, fam.GThread, msgId, "👍", expect: 404);

        // Invalid emoji gets 400.
        await AddReactionAsync(fam.Jeff, fam.GThread, msgId, "", expect: 400);
        await AddReactionAsync(fam.Jeff, fam.GThread, msgId, "hello", expect: 400);
        await AddReactionAsync(fam.Jeff, fam.GThread, msgId, "👍👍", expect: 400);
        await RemoveReactionAsync(fam.Jeff, fam.GThread, msgId, "hello", expect: 400);

        // >20 distinct emojis gets 409.
        string[] emojis =
        [
            "😀", "😃", "😄", "😁", "😆", "😅", "🤣", "😂", "🙂", "🙃",
            "😉", "😊", "😇", "🥰", "😍", "🤩", "😘", "😗", "😚", "😙"
        ];
        foreach (var e in emojis)
            await AddReactionAsync(fam.Jeff, fam.GThread, msgId, e, expect: 200);

        await AddReactionAsync(fam.Amanda, fam.GThread, msgId, "🎉", expect: 409);

        // Archived room gets 409.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/archive");
            s.StatusCodeShouldBe(204);
        });
        await AddReactionAsync(fam.Jeff, fam.GThread, msgId, "😀", expect: 409);
        await RemoveReactionAsync(fam.Jeff, fam.GThread, msgId, "😀", expect: 409);
    }

    [Fact]
    public async Task hidden_scope_message_returns_404_and_broadcasts_respect_visibility()
    {
        var fam = await f.FamilyAsync();
        var hiddenMsgId = Guid.NewGuid();

        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.G))!;
            session.Events.Append(fam.GThread, new MessagePosted(
                hiddenMsgId,
                fam.GThread,
                fam.G,
                room.OrgId,
                AuthorKind.Person,
                fam.Jeff.ToString(),
                "Secret for Jeff",
                Scope.Person(new PersonId(fam.Jeff)).ToString(),
                DateTimeOffset.UtcNow,
                null));
            await session.SaveChangesAsync();
        }

        await using var jeffHub = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeffHub.JoinAsync(fam.GThread);
        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);
        await amandaHub.JoinAsync(fam.GThread);

        // Amanda cannot see the hidden message, so reacting returns 404.
        await AddReactionAsync(fam.Amanda, fam.GThread, hiddenMsgId, "👍", expect: 404);
        await RemoveReactionAsync(fam.Amanda, fam.GThread, hiddenMsgId, "👍", expect: 404);

        // Jeff can react; Jeff's hub receives the event, Amanda's hub does not.
        await AddReactionAsync(fam.Jeff, fam.GThread, hiddenMsgId, "👍", expect: 200);
        await jeffHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageReactionsChanged && p.GetProperty("messageId").GetGuid() == hiddenMsgId);

        // Post a public message and wait for Amanda to receive it so we know her hub is caught up.
        var publicMsgId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "Public message");
        await amandaHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageAlert || (name == "messagePosted" && p.GetProperty("messageId").GetGuid() == publicMsgId));

        amandaHub.Received.Any(e =>
            e.Name == ChatHub.MessageReactionsChanged
            && e.Payload.TryGetProperty("messageId", out var idProp)
            && idProp.GetGuid() == hiddenMsgId).ShouldBeFalse();
    }

    private sealed record PostAccepted(Guid MessageId);
}
