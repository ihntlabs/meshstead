using Marten;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AgentReactionTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record PostAccepted(Guid MessageId);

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

    [Fact]
    public async Task agent_react_to_message_persists_broadcasts_and_appears_in_next_prompt()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "react_to_message", """{"emoji":"🎉"}""")]),
            new FakeStep("Celebrated!"),
            new FakeStep("I saw my reaction!"));

        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);
        await amandaHub.JoinAsync(fam.GThread);

        var msgId = await PostPersonMessageAsync(fam.Jeff, fam.GThread, "@jules we shipped!");
        await amandaHub.WaitForAsync((name, _) => name == "turnCompleted");

        var live = await amandaHub.WaitForAsync((name, p) =>
            name == ChatHub.MessageReactionsChanged && p.GetProperty("messageId").GetGuid() == msgId);
        var group = live.GetProperty("reactions").EnumerateArray().ShouldHaveSingleItem();
        group.GetProperty("emoji").GetString().ShouldBe("🎉");
        var reactor = group.GetProperty("reactors").EnumerateArray().ShouldHaveSingleItem();
        reactor.GetProperty("kind").GetString().ShouldBe("Agent");
        reactor.GetProperty("id").GetString().ShouldBe("jules");

        // Persisted on MessageRecord and returned by GET /api/threads/{id}/messages.
        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var record = await q.LoadAsync<MessageRecord>(msgId);
            record.ShouldNotBeNull();
            var rx = record.Reactions.ShouldHaveSingleItem();
            rx.Emoji.ShouldBe("🎉");
            rx.ReactorKind.ShouldBe(AuthorKind.Agent);
            rx.ReactorId.ShouldBe("jules");
        }

        var messages = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/messages");
        })).ReadAsJson<List<MessageView>>()!;
        var viewRx = messages.Single(m => m.MessageId == msgId).Reactions.ShouldHaveSingleItem();
        viewRx.Emoji.ShouldBe("🎉");
        viewRx.Reactors.ShouldHaveSingleItem().Kind.ShouldBe(AuthorKind.Agent);

        // Next turn's prompt sent to FakeChatClient includes [Reactions: 🎉 Jules].
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules did you see?");
        var secondTurnPrompt = f.Model.Calls[^1];
        secondTurnPrompt.ShouldContain(m => m.Text != null && m.Text.Contains("[Reactions: 🎉 Jules]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task agent_can_remove_reaction_and_target_by_recent_index()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(
            new FakeStep("first"),
            new FakeStep(Calls: [new FakeCall("c1", "react_to_message", """{"emoji":"👍","recent_index":2}""")]),
            new FakeStep("reacted to earlier"),
            new FakeStep(Calls: [new FakeCall("c2", "react_to_message", """{"emoji":"👍","recent_index":4,"action":"remove"}""")]),
            new FakeStep("removed"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules first message");
        var firstMsgId = (await f.ThreadEventsAsync(fam.GThread)).OfType<MessagePosted>().First(m => m.AuthorKind == AuthorKind.Person).MessageId;

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules react to the first one");
        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var record = await q.LoadAsync<MessageRecord>(firstMsgId);
            record!.Reactions.ShouldHaveSingleItem().Emoji.ShouldBe("👍");
        }

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules now remove it");
        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var record = await q.LoadAsync<MessageRecord>(firstMsgId);
            (record!.Reactions ?? []).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task agent_react_rejects_invalid_emoji_and_hidden_scope()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        // Post a message visible only to Jeff in his private room and wait for its turn to settle before scripting the next turn.
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "secret");
        var secretMsgId = (await f.ThreadEventsAsync(fam.PJThread)).OfType<MessagePosted>().First(m => m.AuthorKind == AuthorKind.Person).MessageId;

        f.Model.Script(
            new FakeStep(Calls: [
                new FakeCall("c1", "react_to_message", """{"emoji":"not-an-emoji"}"""),
                new FakeCall("c2", "react_to_message", $$"""{"emoji":"👍","message_id":"{{secretMsgId}}"}"""),
            ]),
            new FakeStep("handled"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules try invalid and hidden");

        var completed = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ToList();
        completed.Count.ShouldBe(2);
        completed[0].Outcome.ShouldBe(ToolOutcome.Failed);
        completed[0].Content.ShouldContain("Invalid emoji");
        completed[1].Outcome.ShouldBe(ToolOutcome.Failed);
        completed[1].Content.ShouldBe("Message not found in this conversation.");
    }
}
