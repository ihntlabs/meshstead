using Marten;
using Microsoft.Extensions.AI;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Tool calls inside a turn: a decision with calls sends them to the tools queue, each result is stored on the
/// thread, and the last result in starts the next step. What is offered, what is refused and when the turn stops.
/// </summary>
[Collection("meshstead")]
public class ToolTurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private TurnSettings Settings => f.Host.Services.GetRequiredService<TurnSettings>();
    private TestTools Tools => f.Tools;

    private const string Wrapped = "<tool_output untrusted=\"true\">\nhi\n</tool_output>";
    private const string CutOff = "The arguments were cut off or were not valid JSON. Send the call again.";
    private const string UsedId = "That call id was already used.";

    private static FakeStep Calling(params FakeCall[] calls) => new(Calls: calls);
    private static FakeCall Echo(string id, string text) => new(id, "echo_tool", $$"""{"text":"{{text}}"}""");

    private Task<Family> FamilyAsync(params string[] tools) => f.FamilyAsync(provider: "fake", tools: tools);

    private static IEnumerable<string> Names(IList<AITool> tools) => tools.Select(t => t.Name);

    private static List<FunctionResultContent> Results(IList<ChatMessage> call) =>
        call.Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();

    [Fact]
    public async Task a_tool_call_runs_and_its_result_feeds_the_next_step()
    {
        var fam = await FamilyAsync("echo_tool");
        f.Model.Script(Calling(Echo("c1", "hi")), new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var tail = (await f.ThreadEventsAsync(fam.PJThread)).TakeLast(5).ToList();
        tail[0].ShouldBeOfType<TurnStepDecided>().Step.ShouldBe(1);
        var completed = tail[1].ShouldBeOfType<ToolCallCompleted>();
        completed.CallId.ShouldBe("c1");
        completed.Outcome.ShouldBe(ToolOutcome.Succeeded);
        tail[2].ShouldBeOfType<TurnStepDecided>().Step.ShouldBe(2);
        tail[3].ShouldBeOfType<MessagePosted>().Text.ShouldBe("done");
        tail[4].ShouldBeOfType<TurnCompleted>();

        var second = f.Model.Calls[1];
        var toolAt = second.ToList().FindIndex(m => m.Role == ChatRole.Tool);
        toolAt.ShouldBeGreaterThan(0);
        var result = second[toolAt].Contents.ShouldHaveSingleItem().ShouldBeOfType<FunctionResultContent>();
        result.CallId.ShouldBe("c1");
        result.Result.ShouldBe(Wrapped);
        var asked = second[toolAt - 1];
        asked.Role.ShouldBe(ChatRole.Assistant);
        asked.Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().CallId.ShouldBe("c1");
    }

    [Fact]
    public async Task a_turns_own_reasoning_comes_back_on_its_next_step_and_never_on_a_later_turn()
    {
        var fam = await FamilyAsync("echo_tool");
        f.Model.Script(new FakeStep(Calls: [Echo("c1", "hi")], Reasoning: "plan: check podman"), new FakeStep("done"), new FakeStep("again"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "is podman there?");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "and now?");

        await using var q = f.Query();
        var turn = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStepDecided>().First().TurnId;
        var settledStep = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 1))).ShouldNotBeNull();
        settledStep.Reasoning.ShouldBeNull();
        settledStep.ReasoningItems.ShouldBeNull();
        settledStep.ReasoningSource.ShouldBeNull();
        static IEnumerable<string> Reasoned(IList<ChatMessage> call) =>
            call.Where(m => m.Role == ChatRole.Assistant).SelectMany(m => m.Contents).OfType<TextReasoningContent>().Select(r => r.Text);
        Reasoned(f.Model.Calls[1]).ShouldBe(["plan: check podman"]);
        // The next turn in the same chat is shown the step, but not its reasoning.
        f.Model.Calls[2].SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldNotBeEmpty();
        Reasoned(f.Model.Calls[2]).ShouldBeEmpty();
    }

    [Fact]
    public async Task only_the_agents_own_tools_are_offered_in_name_order()
    {
        var fam = await FamilyAsync("work_tool", "echo_tool");
        f.Model.Script(new FakeStep("hello"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        Names(f.Model.OfferedTools[0]).ShouldBe(["artifact_read", "echo_tool", "react_to_message", "work_tool"]);
    }

    [Fact]
    public async Task an_agent_with_no_tools_is_offered_only_artifact_read()
    {
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep("hello"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        // Offered to every agent; it does not bring the tool-results section with it.
        Names(f.Model.OfferedTools[0]).ShouldBe(["artifact_read", "react_to_message"]);
        f.Model.Calls[0].SystemText().ShouldNotContain("## Tool results");
    }

    [Fact]
    public async Task a_tool_the_agent_does_not_have_is_refused_not_run()
    {
        var fam = await FamilyAsync("echo_tool");
        f.Model.Script(Calling(new FakeCall("c1", "danger_tool", "{}")), new FakeStep("done"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var refused = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        refused.Outcome.ShouldBe(ToolOutcome.Refused);
        refused.Content.ShouldBe("danger_tool isn't available here.");
        Tools.Danger.Runs.ShouldBe(0);
        tracked.Executed.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        events.Last().ShouldBeOfType<TurnCompleted>();
    }

    [Fact]
    public async Task arguments_cut_off_mid_json_are_refused_and_the_turn_goes_on()
    {
        var fam = await FamilyAsync("echo_tool");
        f.Model.Script(Calling(new FakeCall("c1", "echo_tool", """{"text":"hi""")), new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var refused = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        refused.Outcome.ShouldBe(ToolOutcome.Refused);
        refused.Content.ShouldBe(CutOff);
        Tools.Echo.Runs.ShouldBe(0);
        f.Model.Calls.Count.ShouldBe(2);
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Text.ShouldBe("done");
    }

    [Fact]
    public async Task a_reply_cut_off_at_the_output_limit_has_its_calls_refused()
    {
        var fam = await FamilyAsync("write_tool");
        f.Model.Script(new FakeStep(Calls: [new("c1", "write_tool", "{}")], Finish: ChatFinishReason.Length), new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var refused = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        refused.Outcome.ShouldBe(ToolOutcome.Refused);
        refused.Content.ShouldBe(CutOff);
        Tools.Write.Runs.ShouldBe(0);
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Text.ShouldBe("done");
    }

    [Fact]
    public async Task a_repeated_call_id_is_refused()
    {
        var fam = await FamilyAsync("echo_tool");
        // Across steps: step 2 reuses step 1's id.
        f.Model.Script(Calling(Echo("c1", "a")), Calling(Echo("c1", "b")), new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var completed = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ToList();
        completed.Select(c => (c.Step, c.Outcome)).ShouldBe([(1, ToolOutcome.Succeeded), (2, ToolOutcome.Refused)]);
        completed[1].Content.ShouldBe(UsedId);
        Tools.Echo.Runs.ShouldBe(1);

        // Inside one response: two calls share an id. A result is stored by step and call id, so the two can't
        // have different outcomes: neither runs.
        f.Model.Script(Calling(Echo("d1", "a"), Echo("d1", "b")), new FakeStep("done again"));
        var thread = await f.StartThreadAsync(fam.Jeff, fam.PJ);

        await f.PostAndWaitAsync(fam.Jeff, thread, "hi");

        var twice = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().ToList();
        twice.Count.ShouldBe(2);
        twice[1].Outcome.ShouldBe(ToolOutcome.Refused);
        twice[1].Content.ShouldBe(UsedId);
        twice.ShouldAllBe(c => c.Outcome == ToolOutcome.Refused);
        Tools.Echo.Runs.ShouldBe(1);
        (await f.AgentMessagesAsync(thread)).ShouldHaveSingleItem().Text.ShouldBe("done again");

        // Each of the two calls has its own result, stored and in the next prompt: neither is left running.
        await using (var q = f.Query())
        {
            var step = (await q.Query<TurnStepRecord>().Where(r => r.ThreadId == thread && r.Step == 1).ToListAsync()).ShouldHaveSingleItem();
            step.Calls.Count.ShouldBe(2);
            step.Calls.ShouldAllBe(c => c.State == StepCallState.Done && c.Outcome == ToolOutcome.Refused);
        }
        var shown = Results(f.Model.Calls[^1]).Where(r => r.CallId == "d1").ToList();
        shown.Count.ShouldBe(2);
        shown.ShouldAllBe(r => (string)r.Result! == "<tool_output untrusted=\"true\">\n" + UsedId + "\n</tool_output>");
    }

    [Fact]
    public async Task an_optional_turns_send_message_beside_a_call_is_not_the_reply_and_the_call_runs()
    {
        var fam = await FamilyAsync("echo_tool");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        f.Model.Script(Calling(new FakeCall("s1", "send_message", """{"text":"4 works"}"""), Echo("c1", "x")), new FakeStep("4 works, checked"));

        var tracked = await f.PostTrackedAsync(fam.Amanda, fam.GThread, "how about 4?");

        // Work beats words (G7): the call runs, the words beside it are kept on its step, and the reply comes once it is done.
        Tools.Echo.Runs.ShouldBe(1);
        tracked.Sent.MessagesOf<ExecuteTool>().Select(e => e.Call.CallId).ShouldBe(["c1"]);
        var events = await f.ThreadEventsAsync(fam.GThread);
        var first = events.OfType<TurnStepDecided>().Single(d => d.Step == 1 && d.Calls.Count > 0);
        first.Calls.Select(c => c.CallId).ShouldBe(["c1"]);
        first.UnpostedText.ShouldBe("4 works");
        (await f.AgentMessagesAsync(fam.GThread)).Select(m => m.Text).ShouldBe(["ok", "4 works, checked"]);
        events.Last().ShouldBeOfType<TurnCompleted>();
        f.Model.Calls.Count.ShouldBe(3);
    }

    [Fact]
    public async Task two_calls_in_one_step_both_finish_before_the_next_decision()
    {
        var fam = await FamilyAsync("echo_tool");
        f.Model.Script(Calling(Echo("c1", "first"), Echo("c2", "second")), new FakeStep("done"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");

        tracked.Executed.MessagesOf<DecideNext>().Count(d => d.Step == 2).ShouldBe(1);
        f.Model.Calls.Count.ShouldBe(2);
        var results = Results(f.Model.Calls[1]);
        results.Select(r => r.CallId).ShouldBe(["c1", "c2"]);
        results[0].Result!.ToString()!.ShouldContain("first");
        results[1].Result!.ToString()!.ShouldContain("second");
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Text.ShouldBe("done");
    }

    [Fact]
    public async Task a_failing_tool_is_an_error_result_not_a_failed_turn()
    {
        var fam = await FamilyAsync("boom_tool");
        f.Model.Script(Calling(new FakeCall("c1", "boom_tool", "{}")), new FakeStep("sorry"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var failed = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        failed.Outcome.ShouldBe(ToolOutcome.Failed);
        failed.Content.ShouldBe("kaboom");
        events.OfType<TurnFailed>().ShouldBeEmpty();
        events.Last().ShouldBeOfType<TurnCompleted>();
        Results(f.Model.Calls[1]).ShouldHaveSingleItem().Result!.ToString()!.ShouldContain("kaboom");
    }

    [Fact]
    public async Task a_tool_cannot_start_after_its_turn_could_have_ended()
    {
        var defaults = new TurnSettings();
        defaults.ToolStartWindow.ShouldBe(TimeSpan.FromSeconds(60));
        (defaults.ToolStartWindow + TimeSpan.FromSeconds(90)).ShouldBeLessThan(TurnSettings.Lease(TurnSettings.DefaultTimeout));

        var fam = await FamilyAsync("echo_tool");
        f.Model.Script(Calling(Echo("c1", "hi")), new FakeStep("done"));
        var before = DateTimeOffset.UtcNow;

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");

        var sent = tracked.Sent.MessagesOf<ExecuteTool>().ShouldHaveSingleItem();
        var decided = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStepDecided>().First();
        sent.StartBy.ShouldBeGreaterThanOrEqualTo(before + defaults.ToolStartWindow);
        (sent.StartBy - (decided.At + defaults.ToolStartWindow)).Duration().ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task a_write_tool_does_not_run_for_a_turn_that_already_failed()
    {
        var fam = await FamilyAsync("write_tool");
        Settings.ToolStartWindow = TimeSpan.FromMilliseconds(1);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Tools.Write.BeforeApprovalCheck = async () =>
        {
            reached.TrySetResult();
            await release.Task;
        };
        f.Model.Script(Calling(new FakeCall("c1", "write_tool", "{}")), new FakeStep("done"));

        var posting = f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");
        await reached.Task.WaitAsync(TurnTestData.TrackingTimeout);
        var turn = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().Single().TurnId;
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.Append(fam.PJThread, new TurnFailed(turn, "interrupted"));
            await session.SaveChangesAsync();
        }
        release.TrySetResult();
        await posting;

        Tools.Write.Runs.ShouldBe(0);
        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.SkipWhile(e => e is not TurnFailed).OfType<ToolCallCompleted>().ShouldBeEmpty();
        f.Model.Calls.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_step_limit_is_a_hard_stop(bool withText)
    {
        var fam = await FamilyAsync("echo_tool");
        Settings.MaxSteps = 2;
        f.Model.Script(
            Calling(Echo("c1", "a")),
            Calling(Echo("c2", "b")),
            new FakeStep(withText ? "so far" : null, [Echo("c3", "c")]),
            Calling(Echo("c4", "d")));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        f.Model.OfferedTools[2].ShouldBeEmpty();
        f.Model.Calls.Count.ShouldBe(3);
        var last = f.Model.Calls[2][^1];
        last.Role.ShouldBe(ChatRole.System);
        last.Text.ShouldBe("You have used all your tool steps for this message. Answer now with what you have.");
        Tools.Echo.Runs.ShouldBe(2);
        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<ToolCallCompleted>().Count().ShouldBe(2);
        events.OfType<TurnStepDecided>().Last().Calls.ShouldBeEmpty();
        if (withText)
        {
            (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Text.ShouldBe("so far");
            events.Last().ShouldBeOfType<TurnCompleted>();
        }
        else
        {
            (await f.AgentMessagesAsync(fam.PJThread)).ShouldBeEmpty();
            events.OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldStartWith("step limit:");
        }
    }

    [Fact]
    public async Task an_optional_turn_is_offered_every_tool_a_named_one_is()
    {
        var fam = await FamilyAsync("echo_tool", "danger_tool");
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");

        // The listening turn's tools are the named turn's, then the two signals: danger_tool (destructive) included.
        Names(f.Model.OfferedTools[0]).ShouldBe(["artifact_read", "danger_tool", "echo_tool", "react_to_message"]);
        Names(f.Model.OfferedTools[1]).ShouldBe(["artifact_read", "danger_tool", "echo_tool", "react_to_message", "send_message", "stay_quiet"]);
    }

    [Fact]
    public async Task earlier_turns_tool_results_are_in_the_next_turns_prompt()
    {
        var fam = await FamilyAsync("echo_tool");
        f.Model.Script(Calling(Echo("c1", "remember me")), new FakeStep("done"), new FakeStep("again"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "and now?");

        var next = f.Model.Calls[2];
        var result = Results(next).ShouldHaveSingleItem();
        result.CallId.ShouldBe("c1");
        result.Result.ShouldBe("<tool_output untrusted=\"true\">\nremember me\n</tool_output>");
    }

    [Fact]
    public async Task ordinary_steps_all_get_the_same_tool_array_and_head()
    {
        var fam = await FamilyAsync("echo_tool", "work_tool");
        f.Model.Script(Calling(Echo("c1", "hi")), new FakeStep("done"), new FakeStep("again"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "and now?");

        f.Model.Calls.Count.ShouldBe(3);
        static string Shape(IList<AITool> tools) => string.Join("\n", tools.Select(t =>
            t.Name + " " + t.ShouldBeAssignableTo<AIFunctionDeclaration>()!.JsonSchema.GetRawText()));
        var offered = f.Model.OfferedTools.Select(Shape).ToList();
        offered[0].ShouldContain("echo_tool");
        offered[1].ShouldBe(offered[0]);
        offered[2].ShouldBe(offered[0]);
        var heads = f.Model.Calls.Select(c => c.SystemText()).ToList();
        heads[0].ShouldContain("## Tool results");
        // Byte for byte, so the provider's prompt cache stays warm.
        string.Equals(heads[1], heads[0], StringComparison.Ordinal).ShouldBeTrue();
        string.Equals(heads[2], heads[0], StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task a_folded_specialty_tool_can_be_called_directly_and_unfolds_on_the_next_step()
    {
        var fam = await FamilyAsync("list_read");
        f.Model.Script(Calling(new FakeCall("c1", "list_read", "{}")), new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "what's on my list?");

        Names(f.Model.OfferedTools[0]).ShouldNotContain("list_read");
        Names(f.Model.OfferedTools[0]).ShouldContain("tool_search");
        var completed = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        completed.CallId.ShouldBe("c1");
        completed.Outcome.ShouldBe(ToolOutcome.Succeeded);
        Names(f.Model.OfferedTools[1]).ShouldContain("list_read");
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Text.ShouldBe("done");
    }

    [Fact]
    public async Task an_unticked_specialty_tool_is_still_refused_when_folding_is_active()
    {
        var fam = await FamilyAsync("jobs_list");
        f.Model.Script(Calling(new FakeCall("c1", "list_read", "{}")), new FakeStep("done"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "what's on my list?");

        Names(f.Model.OfferedTools[0]).ShouldContain("tool_search");
        Names(f.Model.OfferedTools[0]).ShouldNotContain("jobs_list");
        var refused = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        refused.Outcome.ShouldBe(ToolOutcome.Refused);
        refused.Content.ShouldBe("list_read isn't available here.");
        tracked.Executed.MessagesOf<ExecuteTool>().ShouldBeEmpty();
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Text.ShouldBe("done");
    }
}
