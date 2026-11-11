using Marten;
using Meshstead.Addressing;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Api;

/// <summary>Turns for an agent that is listening but wasn't asked: silent only when it says so (stay_quiet); text is speech.</summary>
[Collection("meshstead")]
public class OptionalTurnTests(MeshsteadFixture f) : IAsyncLifetime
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
        f.Model.OfferedTools[1].Select(t => t.Name).ShouldBe(["send_message", "stay_quiet"]);
    }

    [Fact]
    public async Task plain_text_on_an_optional_turn_is_the_reply()
    {
        var fam = await EngagedAsync();
        f.Model.PlainText = _ => "Yes, I'm listening.";

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "are you listening?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnPassed>().ShouldBeEmpty();
        events.OfType<TurnCompleted>().Count().ShouldBe(2); // the @jules turn, then this one
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["ok", "Yes, I'm listening."]);
    }

    [Fact]
    public async Task stay_quiet_posts_nothing_and_the_same_turn_with_plain_text_posts()
    {
        var fam = await EngagedAsync();
        // SendMessage unset: the fake calls stay_quiet.

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnPassed>().ShouldHaveSingleItem().Reason.ShouldBeNull();
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(1); // only the earlier @jules reply
        events.OfType<TurnStepDecided>().Last().Calls.ShouldBeEmpty(); // stay_quiet is never a tool step
        events.OfType<TurnStepDecided>().Last().UnpostedText.ShouldBeNull();

        f.Model.PlainText = _ => "4 works";
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "and 5?");
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["ok", "4 works"]);
    }

    [Fact]
    public async Task stay_quiet_with_text_is_silent_and_the_text_is_kept_on_the_step()
    {
        var fam = await EngagedAsync();
        f.Model.Script(new FakeStep(Text: "Not for me.", Calls: [new FakeCall("q1", "stay_quiet", "{}")]));

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnPassed>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(fam.GThread)).Count.ShouldBe(1);
        var decided = events.OfType<TurnStepDecided>().Last();
        decided.UnpostedText.ShouldBe("Not for me.");
        decided.Text.ShouldBeNull();
        decided.Calls.ShouldBeEmpty();
        // The unposted text goes nowhere else: not into the next prompt.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("q2", "stay_quiet", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "ok then");
        f.Model.Calls[^1].AllText().ShouldNotContain(t => t.Contains("Not for me."));
    }

    [Fact]
    public async Task a_step_event_stored_before_the_unposted_text_field_reads_back()
    {
        var fam = await EngagedAsync();
        f.Model.Script(new FakeStep(Text: "Not for me.", Calls: [new FakeCall("q1", "stay_quiet", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().Last().UnpostedText.ShouldBe("Not for me."); // it is there before
        // Strip the field from every step event, as events stored before it existed would be (it is stored as null on the others).
        var schema = f.Host.DocumentStore().Options.Events.DatabaseSchemaName;
        await using (var connection = new Npgsql.NpgsqlConnection(f.ConnectionString))
        {
            await connection.OpenAsync();
            await using var strip = new Npgsql.NpgsqlCommand(
                $"update {schema}.mt_events set data = data - 'unpostedText' - 'UnpostedText' where type = 'turn_step_decided' and (data ? 'unpostedText' or data ? 'UnpostedText')", connection);
            (await strip.ExecuteNonQueryAsync()).ShouldBeGreaterThan(0);
        }

        var decided = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().Last();
        decided.UnpostedText.ShouldBeNull();
        decided.Agent.ShouldBe("jules");
        decided.Calls.ShouldBeEmpty();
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
