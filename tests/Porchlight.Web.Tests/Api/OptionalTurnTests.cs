using Marten;
using Porchlight.Addressing;
using Porchlight.Rooms;

namespace Porchlight.Web.Tests.Api;

/// <summary>Turns for an agent that is listening but wasn't asked: silent unless it calls send_message.</summary>
[Collection("porchlight")]
public class OptionalTurnTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private EngagementSettings Engagement => f.Host.Services.GetRequiredService<EngagementSettings>();

    /// <summary>Family with jules listening in G (after one @jules exchange).</summary>
    private async Task<Family> EngagedAsync()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        return fam;
    }

    private Task PostAsync(Guid person, Guid thread, string text) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });

    private async Task<IReadOnlyList<object>> WaitForEventsAsync(Guid thread, Func<IReadOnlyList<object>, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var events = await f.ThreadEventsAsync(thread);
            if (done(events)) return events;
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Expected thread events did not arrive: " + string.Join(", ", events.Select(e => e.GetType().Name)));
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task engaged_agent_passes_by_default_and_posts_nothing()
    {
        var fam = await EngagedAsync();
        f.Model.SendMessage = _ => null;
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);
        await jeff.JoinAsync(fam.GThread);

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnPassed>().ShouldHaveSingleItem();
        events.OfType<TurnStarted>().Last().Mode.ShouldBe(TurnMode.Optional);
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(1); // only the earlier @jules reply
        jeff.Received.Select(r => r.Name).ShouldNotContain("turnStarted"); // no typing bubble that ends in nothing
        jeff.Received.Select(r => r.Name).ShouldNotContain("turnDelta");
    }

    [Fact]
    public async Task engaged_agent_speaks_only_through_send_message()
    {
        var fam = await EngagedAsync();
        f.Model.SendMessage = _ => "4 works";

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");

        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["ok", "4 works"]);
        f.Model.OfferedTools[0].ShouldBeEmpty(); // the @jules turn is a plain reply
        f.Model.OfferedTools[1].ShouldHaveSingleItem().Name.ShouldBe("send_message");
    }

    [Fact]
    public async Task plain_text_without_the_tool_is_a_pass()
    {
        var fam = await EngagedAsync();
        // SendMessage unset: the fake answers with plain text and no tool call.

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnPassed>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task optional_failure_reaches_admins_only()
    {
        var fam = await EngagedAsync();
        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff);     // admin
        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda); // member
        await jeff.JoinAsync(fam.GThread);
        await amanda.JoinAsync(fam.GThread);
        f.Model.ThrowAfterChunks = 0;

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");

        var toJeff = await jeff.WaitForAsync((n, _) => n == "turnFailed");
        toJeff.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("fake provider exploded");
        amanda.Received.Select(r => r.Name).ShouldNotContain("turnFailed");
    }

    [Fact]
    public async Task optional_turn_skipped_when_no_longer_engaged()
    {
        var fam = await EngagedAsync();
        Engagement.Debounce = TimeSpan.FromSeconds(1);
        var calls = f.Model.Calls.Count;

        await PostAsync(fam.Amanda, fam.GThread, "how about 4?");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(fam.GThread, new AgentDisengaged("jules", DisengageReason.Dismissed, fam.Jeff, DateTimeOffset.UtcNow));
            await s.SaveChangesAsync();
        }

        var events = await WaitForEventsAsync(fam.GThread, e => e.OfType<TurnSkipped>().Any());
        events.OfType<TurnSkipped>().ShouldHaveSingleItem().Reason.ShouldBe("not-engaged");
        f.Model.Calls.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task burst_of_messages_is_one_turn()
    {
        var fam = await EngagedAsync();
        Engagement.Debounce = TimeSpan.FromSeconds(1);
        f.Model.SendMessage = _ => null;
        var calls = f.Model.Calls.Count;

        await PostAsync(fam.Jeff, fam.GThread, "how about");
        await PostAsync(fam.Jeff, fam.GThread, "4?");

        var events = await WaitForEventsAsync(fam.GThread, e => e.OfType<TurnSkipped>().Any() && e.OfType<TurnPassed>().Any());
        events.OfType<TurnSkipped>().ShouldHaveSingleItem().Reason.ShouldBe("superseded");
        f.Model.Calls.Count.ShouldBe(calls + 1);
        var history = f.Model.Calls[^1].AllText().ToList();
        history.ShouldContain("[Jeff] how about");
        history.ShouldContain("[Jeff] 4?");
    }

    [Fact]
    public async Task agent_sent_away_while_thinking_says_nothing()
    {
        var fam = await EngagedAsync();
        f.Model.SendMessage = _ => "4 works";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCall(gate);
        var calls = f.Model.Calls.Count;

        await PostAsync(fam.Amanda, fam.GThread, "how about 4?");
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (f.Model.Calls.Count == calls && DateTime.UtcNow < deadline) await Task.Delay(50); // the model is "thinking"
        f.Model.Calls.Count.ShouldBe(calls + 1);

        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Url($"/api/threads/{fam.GThread}/agents/jules/send-away"); s.StatusCodeShouldBe(204); });
        gate.SetResult();

        await WaitForEventsAsync(fam.GThread, e => e.OfType<TurnPassed>().Any());
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(1); // only the earlier @jules reply
    }
}
