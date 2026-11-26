using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Stop: anyone in a chat can end the turn running in it. A stopped turn makes no further model call, a card it waits on is withdrawn
/// at once, and the turn passes as "stopped".
/// </summary>
[Collection("meshstead")]
public class StopTurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: ["held_tool", "danger_tool"]);

    private async Task<int> StopAsync(Guid person, Guid thread, Guid turn)
    {
        var result = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/threads/{thread}/turns/{turn}/stop"); s.IgnoreStatusCode(); });
        return result.Context.Response.StatusCode;
    }

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    private async Task<IReadOnlyList<object>> EventsWhenAsync(Guid thread, Func<IReadOnlyList<object>, bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        IReadOnlyList<object> events;
        while (!done(events = await f.ThreadEventsAsync(thread)))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(25);
        }
        return events;
    }

    [Fact]
    public async Task stopping_a_turn_between_steps_ends_it_without_another_model_call()
    {
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "held_tool", "{}")]), new FakeStep("NEVER-SAID"));
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Json(new { text = "hold on" }).ToUrl($"/api/threads/{fam.PJThread}/messages"); s.StatusCodeShouldBe(202); });
        await f.Tools.Held.Gate.WaitForStartsAsync(1);
        var turn = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStepDecided>().Single().TurnId;

        (await StopAsync(fam.Jeff, fam.PJThread, turn)).ShouldBe(204);
        f.Tools.Held.Gate.Release();

        var events = await EventsWhenAsync(fam.PJThread, e => e.OfType<TurnPassed>().Any(), "the turn to end");
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(turn, "stopped"));
        (await RecordAsync(turn)).Status.ShouldBe(TurnStatus.Passed);
        f.Model.Calls.Count.ShouldBe(1);
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task stopping_a_turn_waiting_on_a_card_withdraws_the_card_and_ends_it()
    {
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]), new FakeStep("NEVER-SAID"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "tidy up");
        var asked = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ => (await StopAsync(fam.Jeff, fam.PJThread, asked.TurnId)).ShouldBe(204)));

        var events = await EventsWhenAsync(fam.PJThread, e => e.OfType<TurnPassed>().Any(), "the turn to end");
        events.OfType<ApprovalDecided>().ShouldHaveSingleItem().Reason.ShouldBe("stopped");
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe("Stopped by a person, so this was not run.");
        events.OfType<TurnPassed>().ShouldHaveSingleItem().ShouldBe(new TurnPassed(asked.TurnId, "stopped"));
        f.Tools.Danger.Runs.ShouldBe(0);
        f.Model.Calls.Count.ShouldBe(1);
        await using var q = f.Query();
        (await q.LoadAsync<ConversationThread>(fam.PJThread))!.PendingApprovals.ShouldBeEmpty();
    }

    [Fact]
    public async Task someone_not_in_the_chat_cannot_stop_its_turn()
    {
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "tidy up");
        var asked = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        var before = (await f.ThreadEventsAsync(fam.PJThread)).Count;

        (await StopAsync(fam.Amanda, fam.PJThread, asked.TurnId)).ShouldBe(404);

        (await f.ThreadEventsAsync(fam.PJThread)).Count.ShouldBe(before);
    }
}
