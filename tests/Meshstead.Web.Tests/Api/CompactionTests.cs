using System.ClientModel;
using Microsoft.Extensions.AI;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A long thread is summarised once, for the audience of the turn that needed it, and the turn then answers with
/// the summary in place of the older history. One attempt per decision: it never loops.
/// </summary>
[Collection("meshstead")]
public class CompactionTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Overflow = "This model's maximum context length is 1000 tokens";

    [Fact]
    public async Task a_long_thread_is_summarized_once_and_then_answered()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        var seeded = await f.SeedLongAsync(fam.GThread, fam.Jeff);
        // A summarizer with room to read the whole old history; the agent's own window is far too small for it.
        f.UseBigSummarizer();
        f.Model.Script(new FakeStep("SUMMARY-ONE", InputTokens: 900, OutputTokens: 40), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var events = (await f.ThreadEventsAsync(fam.GThread)).ToList();
        var compacted = events.OfType<ThreadCompacted>().ShouldHaveSingleItem();
        events.IndexOf(compacted).ShouldBeLessThan(events.IndexOf(events.OfType<TurnStepDecided>().ShouldHaveSingleItem()));
        compacted.Audience.ShouldBe(new[] { fam.Jeff, fam.Amanda }.Order().ToList());
        compacted.BuiltWithGuest.ShouldBeFalse();
        compacted.Text.ShouldBe("SUMMARY-ONE");
        var trigger = (await f.MessageAsync(fam.GThread, "@jules what now?")).Version;
        compacted.UpToVersion.ShouldBeLessThan(trigger);
        compacted.Usage.ShouldNotBeNull().InputTokens.ShouldBe(900);
        compacted.Usage.OutputTokens.ShouldBe(40);

        f.Model.Calls.Count.ShouldBe(2);
        var summarizer = f.Model.Calls[0];
        summarizer.IsSummarizer().ShouldBeTrue();
        summarizer.Everything().ShouldContain(t => t.Contains(seeded[0]));

        var answer = f.Model.Calls[1];
        answer[0].Role.ShouldBe(ChatRole.System);
        answer[1].Role.ShouldBe(ChatRole.User);
        answer[1].Text.ShouldBe(PromptBuilder.SummaryPrefix + "SUMMARY-ONE");
        answer[1].Text.ShouldStartWith("[Earlier in this conversation");
        answer.Everything().ShouldNotContain(t => t.Contains(seeded[0]));
        // The tail is a fifth of the window: 200 tokens, which is three of the 200-character messages, never all of them.
        seeded.Count(text => answer.Everything().Any(t => t.Contains(text))).ShouldBe(3);
        answer[^2].Text.ShouldBe("[Jeff] @jules what now?");
        answer[^1].Text.ShouldStartWith("## This turn\nYou are talking with Jeff."); // the tail follows the latest message
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("answer");
    }

    [Fact]
    public async Task the_next_turn_reuses_the_summary_and_the_same_head()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-ONE"), new FakeStep("answer"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        f.Model.Script(new FakeStep("answer two"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and then?");

        f.Model.Calls.Count.ShouldBe(3, "the second turn makes no summarizer call");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
        var first = f.Model.Calls[1];
        var second = f.Model.Calls[2];
        second.SystemText().ShouldBe(first.SystemText());
        second[1].Text.ShouldBe(first[1].Text);
        second[1].Text.ShouldStartWith("[Earlier in this conversation");
    }

    [Fact]
    public async Task a_summary_call_is_counted_as_usage()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-ONE", InputTokens: 900, OutputTokens: 40), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        await using var q = f.Query();
        var call = (await q.Query<ProviderCallRecord>().Where(c => c.ThreadId == fam.GThread && c.Purpose == "compaction").ToListAsync()).ShouldHaveSingleItem();
        call.Provider.ShouldBe("fake");
        call.Model.ShouldBe("m");
        call.InputTokens.ShouldBe(900);
        call.OutputTokens.ShouldBe(40);
    }

    [Fact]
    public async Task an_overflow_error_compacts_and_then_answers()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep(Throw: new ClientResultException(Overflow)), new FakeStep("SUMMARY"), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ThreadCompacted>().ShouldHaveSingleItem();
        events.OfType<TurnFailed>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("answer");
        f.Model.Calls.Count.ShouldBe(3);
    }

    [Fact]
    public async Task a_reported_window_is_used_when_the_agent_has_none()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.ReportedWindows["m"] = 1_000;
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY"), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
        f.Model.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task an_overflow_limit_lowers_the_window_for_the_next_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.ReportedWindows["m"] = 100_000;
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep(Throw: new ClientResultException("maximum context length is 1000 tokens")),
            new FakeStep("SUMMARY-1"), new FakeStep("answer", InputTokens: 900));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();

        // A second turn, with more said since: it compacts before it calls, with no overflow to tell it.
        await f.SeedLongAsync(fam.GThread, fam.Amanda, count: 10, from: 100);
        f.Model.Script(new FakeStep("SUMMARY-2"), new FakeStep("answer 2"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and then?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ThreadCompacted>().Count().ShouldBe(2);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        f.Model.Calls.Count.ShouldBe(5);
        f.Model.Calls[3].IsSummarizer().ShouldBeTrue();
        f.Model.Calls[3].Everything().ShouldContain(t => t.Contains("SUMMARY-1"), "the earlier summary is folded into the new one");
    }

    [Fact]
    public async Task an_overflow_after_compacting_fails_the_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep(Throw: new ClientResultException(Overflow)), new FakeStep("SUMMARY"),
            new FakeStep(Throw: new ClientResultException(Overflow)));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ThreadCompacted>().ShouldHaveSingleItem();
        events.OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldStartWith("context:");
        f.Model.Calls.Count.ShouldBe(3, "one compaction per decision, then the turn fails");
    }

    [Fact]
    public async Task a_message_too_big_to_summarize_around_is_sent_anyway_once()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        f.Model.Script(new FakeStep("answer"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, new string('y', 4_000));

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ThreadCompacted>().ShouldBeEmpty();
        tracked.Executed.MessagesOf<CompactThread>().ShouldHaveSingleItem();
        var decisions = tracked.Executed.MessagesOf<DecideNext>().ToList();
        decisions.Count.ShouldBe(2);
        decisions.ShouldContain(d => d.Compacted);
        f.Model.Calls.Count.ShouldBe(1);
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Text.ShouldBe("answer");
    }

    [Fact]
    public async Task a_steps_source_tags_include_the_summarys()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        await f.AppendSummaryAsync(fam.PJThread, [fam.Jeff], "HEALTH-SUMMARY", ["health"]);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "do the thing");

        f.Model.Calls[0].Everything().ShouldContain(t => t.Contains("HEALTH-SUMMARY"));
        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnStepDecided>().ShouldHaveSingleItem().SourceTags.ShouldContain("health");
        events.OfType<ApprovalRequested>().ShouldHaveSingleItem().SourceTags.ShouldContain("health");
    }

    [Fact]
    public async Task tool_results_are_cleared_before_summarizing()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["work_tool"]);
        await f.SetContextWindowAsync(1_000);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "work_tool", "{}")]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "check work");
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains("bonus 9000"), "the result was there to be cleared");

        await f.SeedLongAsync(fam.PJThread, fam.Jeff);
        f.UseBigSummarizer();
        f.Model.Script(new FakeStep("SUMMARY"), new FakeStep("answer"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "what now?");

        var summarizer = f.Model.Calls[2];
        summarizer.IsSummarizer().ShouldBeTrue();
        summarizer.Everything().ShouldContain(t => t.Contains("[tool output cleared]"));
        summarizer.Everything().ShouldNotContain(t => t.Contains("bonus 9000"));
        // What the cleared result carried still marks the summary.
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem().SourceTags.ShouldContain("work");
    }

    [Fact]
    public async Task a_new_summary_keeps_the_tags_of_the_one_it_folds_in()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "the quarterly numbers", tags: ["work"]);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-1"), new FakeStep("answer", InputTokens: 900));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        await f.SeedLongAsync(fam.GThread, fam.Amanda, count: 10, from: 100);
        f.Model.Script(new FakeStep("SUMMARY-2"), new FakeStep("answer 2"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and then?");

        var summaries = (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ToList();
        summaries.Count.ShouldBe(2);
        summaries[0].SourceTags.ShouldContain("work");
        // The tagged message is not in the second summary's range; its tag comes with the summary folded in.
        summaries[1].SourceTags.ShouldContain("work");
        summaries[1].UpToVersion.ShouldBeGreaterThan(summaries[0].UpToVersion);
        // The newest summary is the one used.
        var answer = f.Model.Calls[^1];
        answer[1].Text.ShouldContain("SUMMARY-2");
        answer[1].Text.ShouldNotContain("SUMMARY-1");
    }

    [Fact]
    public async Task what_was_added_since_the_last_call_counts_on_top_of_it()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        f.Model.Script(new FakeStep("ok", InputTokens: 500));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "first");

        // 500 last time, and about 330 more since: over three quarters of 1,000, though neither is alone.
        await f.SeedLongAsync(fam.PJThread, fam.Jeff, count: 6);
        f.Model.Script(new FakeStep("SUMMARY"), new FakeStep("ok again"));
        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "second");

        tracked.Executed.MessagesOf<CompactThread>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task the_summarizer_input_fits_the_summarizers_window()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        var seeded = await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY"), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        // The summarizer is the agent's own model, so its window is the agent's: 1,000 tokens.
        var budget = CompactionPolicy.SummarizerBudget(1_000, new CompactionSettings().MaxSummaryTokens, new CompactionSettings().MaxInputChars);
        var summarizer = f.Model.Calls[0];
        summarizer[0].Text.ShouldBe(SummaryPrompt.For(budget.SummaryTokens));
        var input = summarizer[1].Text;
        input.Length.ShouldBeLessThanOrEqualTo(budget.InputChars);
        (CompactionPolicy.Estimate(summarizer[0].Text) + CompactionPolicy.Estimate(input) + budget.SummaryTokens).ShouldBeLessThan(1_000);
        // The newest of what is summarised is kept, the oldest dropped.
        input.ShouldNotContain(seeded[0]);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
        var newestSummarised = seeded.Last(t => !f.Model.Calls[1].Everything().Any(x => x.Contains(t)));
        input.ShouldContain(newestSummarised);
    }

    [Fact]
    public async Task the_check_before_a_call_renews_the_lease()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCall(gate);
        f.Model.Script(new FakeStep("answer"));

        // Too big to send as it is, and nothing to summarise: the check hands over to compaction, which hands back.
        var posting = f.PostTrackedAsync(fam.Jeff, fam.PJThread, new string('y', 4_000));
        TurnStepRetried? renewal = null;
        for (var i = 0; i < 200 && renewal is null; i++)
        {
            await Task.Delay(50);
            renewal = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStepRetried>().FirstOrDefault();
        }

        try
        {
            renewal.ShouldNotBeNull().Reason.ShouldStartWith("context:");
            renewal.Attempt.ShouldBe(0);
            var started = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().ShouldHaveSingleItem();
            await using var q = f.Query();
            // Held inside the model call that follows: the latest activity is the renewal, after the claim.
            var record = (await q.LoadAsync<TurnRecord>(renewal.TurnId)).ShouldNotBeNull();
            record.LastActivityAt.ShouldBe(renewal.At);
            (record.LastActivityAt!.Value > started.At).ShouldBeTrue();
        }
        finally
        {
            gate.TrySetResult();
            await posting;
        }
    }

    [Fact]
    public async Task a_retried_step_keeps_its_attempt_count_through_compaction()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Host.Services.GetRequiredService<TurnSettings>().RetryDelays = [TimeSpan.FromHours(1)]; // played by the test
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep(Throw: new HttpRequestException("boom")), new FakeStep(Throw: new ClientResultException(Overflow)),
            new FakeStep("SUMMARY"), new FakeStep("answer"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.GThread, "@jules what now?");
        var played = await tracked.PlayScheduledMessagesAsync(TurnTestData.TrackingTimeout);

        played.Executed.MessagesOf<CompactThread>().ShouldHaveSingleItem().Attempt.ShouldBe(1);
        played.Executed.MessagesOf<DecideNext>().ShouldContain(d => d.Compacted && d.Attempt == 1);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("answer");
    }

    [Fact]
    public async Task a_parked_turn_keeps_its_trigger_and_steps_when_another_turn_compacts()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        var older = await f.SeedLongAsync(fam.GThread, fam.Jeff, count: 20);
        // Turn A asks for a call that waits on Amanda, and parks.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "danger_tool", "{}")]));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules please do it");
        var asked = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        var triggerA = await f.MessageAsync(fam.GThread, "@jules please do it");

        // Turn B, in the same thread, compacts: the thread has grown past a small window meanwhile.
        await f.SeedLongAsync(fam.GThread, fam.Jeff, count: 20, from: 100);
        await f.SetContextWindowAsync(1_000);
        f.Model.Script(new FakeStep("SUMMARY-B"), new FakeStep("answer B"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");
        var compacted = (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
        compacted.TurnId.ShouldNotBe(asked.TurnId);
        f.Model.Calls[1].IsSummarizer().ShouldBeTrue();

        // A is granted: the tool runs, and A carries on.
        f.Model.Reply = _ => "all done";
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Amanda);
                s.Post.Url($"/api/threads/{fam.GThread}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

        var resumed = f.Model.Calls[^1];
        resumed.IsSummarizer().ShouldBeFalse();
        var trigger = resumed.ToList().FindIndex(m => m.Role == ChatRole.User && m.Text == "[Amanda] @jules please do it");
        trigger.ShouldBeGreaterThan(0, "the resumed prompt lost the trigger it answers");
        var call = resumed.ToList().FindIndex(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "c1"));
        var result = resumed.ToList().FindIndex(m => m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "c1"));
        call.ShouldBeGreaterThan(trigger, "the resumed prompt lost its own step");
        result.ShouldBeGreaterThan(call, "the resumed prompt lost the approved tool's result");
        resumed[result].Contents.OfType<FunctionResultContent>().Single(r => r.CallId == "c1").Result!.ToString()!.ShouldContain("done");
        result.ShouldBe(resumed.Count - 2, "the prompt ends with the trigger, its step, the result and the tail");
        resumed[^1].Text.ShouldStartWith("## This turn\nYou are talking with Amanda.");
        resumed.Everything().ShouldContain(t => t.Contains("SUMMARY-B"));
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["answer B", "all done"]);

        // B still summarised what was older than A's trigger, and stopped short of it.
        compacted.UpToVersion.ShouldBeLessThan(triggerA.Version);
        var newestOlder = older[^1];
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains(newestOlder));
        f.Model.Calls[1].Everything().ShouldNotContain(t => t.Contains("@jules please do it"));
    }

    [Fact]
    public async Task a_summary_that_fails_before_the_call_still_answers_the_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        // Not transient (no status, no transport fault, no overflow): retrying would not help.
        f.Model.Script(new FakeStep(Throw: new ClientResultException("the summarizer refused")), new FakeStep("answer"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        events.OfType<ThreadCompacted>().ShouldBeEmpty();
        tracked.Executed.MessagesOf<DecideNext>().ShouldContain(d => d.Compacted);
        f.Model.Calls.Count.ShouldBe(2);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("answer");

        // The next turn is not stuck behind it either.
        f.Model.Script(new FakeStep("SUMMARY"), new FakeStep("answer two"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules and then?");
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["answer", "answer two"]);
    }

    [Fact]
    public async Task an_empty_summary_before_the_call_still_answers_the_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("   "), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        events.OfType<ThreadCompacted>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("answer");
    }

    [Fact]
    public async Task a_transient_summarizer_error_is_retried_and_then_succeeds()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Host.Services.GetRequiredService<TurnSettings>().RetryDelays = [TimeSpan.FromHours(1)]; // played by the test
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep(Throw: new HttpRequestException("boom")), new FakeStep("SUMMARY"), new FakeStep("answer"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.GThread, "@jules what now?");
        // The retry is scheduled, not run inline, and is recorded with why.
        tracked.Scheduled.MessagesOf<CompactThread>().ShouldHaveSingleItem().Attempt.ShouldBe(1);
        var retried = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepRetried>().ToList();
        retried.ShouldContain(r => r.Attempt == 1 && r.Reason.StartsWith("summary:"));
        (await f.AgentMessagesAsync(fam.GThread)).ShouldBeEmpty();

        var played = await tracked.PlayScheduledMessagesAsync(TurnTestData.TrackingTimeout);

        played.Executed.MessagesOf<CompactThread>().ShouldHaveSingleItem().Attempt.ShouldBe(1);
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        events.OfType<ThreadCompacted>().ShouldHaveSingleItem().Text.ShouldBe("SUMMARY");
        f.Model.Calls.Count.ShouldBe(3);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().Text.ShouldBe("answer");
    }

    [Fact]
    public async Task a_summary_that_fails_after_an_overflow_fails_the_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep(Throw: new ClientResultException(Overflow)), new FakeStep(Throw: new ClientResultException("the summarizer refused")));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ThreadCompacted>().ShouldBeEmpty();
        events.OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldStartWith("summary:");
        f.Model.Calls.Count.ShouldBe(2, "the call that overflowed is not tried again without a summary");
        (await f.AgentMessagesAsync(fam.GThread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_empty_summary_after_an_overflow_fails_the_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep(Throw: new ClientResultException(Overflow)), new FakeStep(""));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldStartWith("summary:");
        f.Model.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task a_short_thread_is_not_compacted()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        f.Model.Script(new FakeStep("hello"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");

        tracked.Executed.MessagesOf<CompactThread>().ShouldBeEmpty();
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ThreadCompacted>().ShouldBeEmpty();
        f.Model.Calls.ShouldHaveSingleItem()[1].Text.ShouldBe("[Jeff] hi");
    }

    /// <summary>
    /// A job's messages reach the summarizer named as the job's (scheduling S1, Task 2), never by its id: its trigger with its
    /// instruction, and a post it made with no model cleared, as a tool's output is.
    /// </summary>
    [Fact]
    public async Task a_summary_names_a_job_post_as_scheduled()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var owner = w.MemberA;
        var thread = await f.StartThreadAsync(owner, w.PrivateA);
        var job = Guid.NewGuid();
        await f.SetContextWindowAsync(1_000, SkillWorld.Agent);
        await f.SeedJobPostAsync(thread, owner, job, "Check the page each morning.", JobPart.Trigger);
        await f.SeedJobPostAsync(thread, owner, job, "OUTSIDE-4242 the page changed", JobPart.Output);
        await f.SeedLongAsync(thread, owner);
        f.UseBigSummarizer();
        f.Model.Script(new FakeStep("SUMMARY-ONE"), new FakeStep("answer"));

        await f.PostAndWaitAsync(owner, thread, "what now?");

        var summarizer = f.Model.Calls[0];
        summarizer.IsSummarizer().ShouldBeTrue();
        var input = summarizer[1].Text;
        input.ShouldStartWith("[Scheduled · Page check] Check the page each morning.\n[Scheduled · Page check] [tool output cleared]\n", Case.Sensitive);
        input.ShouldNotContain("OUTSIDE-4242");
        input.ShouldNotContain(job.ToString());
    }
}

/// <summary>Helpers for compaction tests.</summary>
public static class CompactionTestData
{
    /// <summary>Seed <paramref name="i"/>'s text: 200 characters, starting with a unique tag.</summary>
    public static string Long(int i) => $"seed-{i:000} ".PadRight(200, 'x');

    /// <summary>Seeds <paramref name="count"/> 200-character messages, oldest first; returns their texts.</summary>
    public static async Task<List<string>> SeedLongAsync(this MeshsteadFixture f, Guid thread, Guid author, int count = 40, int from = 0)
    {
        var texts = Enumerable.Range(from, count).Select(Long).ToList();
        foreach (var text in texts) await f.SeedMessageAsync(thread, author, text);
        return texts;
    }

    /// <summary>The summarizer is model "summarizer" of the fake provider, which reports a 100,000-token window.</summary>
    public static void UseBigSummarizer(this MeshsteadFixture f)
    {
        f.Host.Services.GetRequiredService<CompactionSettings>().Model = "summarizer";
        f.Model.ReportedWindows["summarizer"] = 100_000;
    }

    /// <summary>True when the call is a summarizer call: its system message is the summarizer's instructions.</summary>
    public static bool IsSummarizer(this IList<ChatMessage> call) =>
        call.Count > 0 && call[0].Role == ChatRole.System && call[0].Text.StartsWith(SummaryPrompt.Instructions[..60], StringComparison.Ordinal);

    /// <summary>Sets agent jules's context window directly on its document.</summary>
    public static async Task SetContextWindowAsync(this MeshsteadFixture f, int? window, string agent = "jules")
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var definition = (await session.LoadAsync<AgentDefinition>(agent)).ShouldNotBeNull();
        definition.ContextWindow = window;
        session.Store(definition);
        await session.SaveChangesAsync();
    }

    public static async Task<MessageRecord> MessageAsync(this MeshsteadFixture f, Guid thread, string text)
    {
        await using var q = f.Query();
        return (await q.Query<MessageRecord>().Where(m => m.ThreadId == thread && m.Text == text).ToListAsync()).ShouldHaveSingleItem();
    }

    /// <summary>Test-only: appends a summary covering the thread so far, for <paramref name="audience"/>.</summary>
    public static async Task AppendSummaryAsync(this MeshsteadFixture f, Guid threadId, Guid[] audience, string text, string[] tags, bool builtWithGuest = false)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var thread = (await session.LoadAsync<ConversationThread>(threadId)).ShouldNotBeNull();
        var version = (await session.Events.FetchStreamStateAsync(threadId)).ShouldNotBeNull().Version;
        session.Events.Append(threadId, new ThreadCompacted(Guid.NewGuid(), threadId, thread.RoomId, thread.OrgId, Guid.NewGuid(), "jules",
            [.. audience.Order()], builtWithGuest, version, text, [.. tags], null, DateTimeOffset.UtcNow));
        await session.SaveChangesAsync();
    }
}
