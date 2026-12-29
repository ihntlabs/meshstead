using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Subagents;

[Collection("meshstead")]
public class SubagentDelegationSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static bool IsSubagentPrompt(IList<ChatMessage> msgs, int? depth = null)
    {
        var sys = msgs.FirstOrDefault()?.Text ?? "";
        if (!sys.Contains("## Subagent execution", StringComparison.Ordinal)) return false;
        return depth is null || PromptText(msgs).Contains($"depth {depth}/", StringComparison.Ordinal);
    }

    private static string PromptText(IList<ChatMessage> msgs) =>
        string.Join("\n", msgs.SelectMany(m => m.Text is { Length: > 0 } t ? [t] : Array.Empty<string>()));

    private static void ScriptByRole(
        FakeChatClient model,
        Queue<FakeStep> parentSteps,
        Queue<FakeStep>? depth1Steps = null,
        Queue<FakeStep>? depth2Steps = null)
    {
        model.ChooseStep = (msgs, _) =>
        {
            if (IsSubagentPrompt(msgs, 2) && depth2Steps is { Count: > 0 })
                return depth2Steps.Dequeue();
            if (IsSubagentPrompt(msgs, 1) && depth1Steps is { Count: > 0 })
                return depth1Steps.Dequeue();
            if (!IsSubagentPrompt(msgs) && parentSteps.Count > 0)
                return parentSteps.Dequeue();
            return null;
        };
    }

    [Fact]
    public async Task delegate_task_spawns_isolated_child_with_clean_context_and_injects_completion_into_parent_thread()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "current_time"]);
        // Seed prior parent thread message that MUST NOT leak into the isolated child's context.
        await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "CONFIDENTIAL_PARENT_CHATTER_TOKEN");

        ScriptByRole(
            f.Model,
            parentSteps: new(
            [
                new FakeStep(Calls:
                [
                    new FakeCall("d1", "delegate_task", JsonSerializer.Serialize(new
                    {
                        task = "Check the current time and report back.",
                        max_steps = 5,
                    })),
                ]),
                new FakeStep(Text: "I delegated this to a subagent."),
                new FakeStep(Text: "Here is the verified subagent result."),
            ]),
            depth1Steps: new(
            [
                new FakeStep(Calls: [new FakeCall("sub_c1", "current_time", "{}")]),
                new FakeStep(Text: "Subagent report: current time checked cleanly."),
            ]));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Please delegate a time check.");

        f.Model.Calls.Count.ShouldBe(5);

        var childCalls = f.Model.Calls.Where(c => IsSubagentPrompt(c, 1)).ToList();
        childCalls.Count.ShouldBe(2);
        foreach (var childPrompt in childCalls)
        {
            childPrompt.Select(m => m.Text ?? "").ShouldAllBe(t => !t.Contains("CONFIDENTIAL_PARENT_CHATTER_TOKEN", StringComparison.Ordinal));
            PromptText(childPrompt).ShouldContain("Check the current time and report back.");
        }

        // Parent's final woken turn must see the injected AuthorKind.Subagent completion message.
        var parentCalls = f.Model.Calls.Where(c => !IsSubagentPrompt(c)).ToList();
        parentCalls.Count.ShouldBe(3);
        PromptText(parentCalls[^1]).ShouldContain("Subagent report: current time checked cleanly.");

        await using var q = f.Query();
        var runs = await q.Query<SubagentRun>().Where(r => r.ParentThreadId == fam.PJThread).ToListAsync();
        var run = runs.ShouldHaveSingleItem();
        run.Status.ShouldBe(SubagentStatus.Completed);
        run.Depth.ShouldBe(1);
        run.MaxSteps.ShouldBe(5);
        run.Step.ShouldBe(2);
        run.CompletionInjected.ShouldBeTrue();
        run.AllowedTools.ShouldContain("current_time");

        var subagentMessages = await q.Query<MessageRecord>()
            .Where(m => m.ThreadId == fam.PJThread && m.AuthorKind == AuthorKind.Subagent)
            .ToListAsync();
        var posted = subagentMessages.ShouldHaveSingleItem();
        posted.Text.ShouldContain("Subagent report: current time checked cleanly.");
        posted.Subagent.ShouldNotBeNull().RunId.ShouldBe(run.Id);
    }

    [Fact]
    public async Task child_toolset_is_intersected_with_parent_and_excess_tools_are_refused()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "current_time"]);
        // Coder agent has MORE tools than parent jules (list_read, list_add), and lacks delegate_task.
        await f.CreateAgentAsync(fam.Jeff, id: "coder", provider: "fake", displayName: "Coder",
            tools: ["current_time", "list_read", "list_add"]);

        ScriptByRole(
            f.Model,
            parentSteps: new(
            [
                new FakeStep(Calls:
                [
                    new FakeCall("d1", "delegate_task", JsonSerializer.Serialize(new
                    {
                        task = "Try calling list_read then summarize.",
                        agent = "coder",
                    })),
                ]),
                new FakeStep(Text: "Delegated to coder."),
                new FakeStep(Text: "Coder finished."),
            ]),
            depth1Steps: new(
            [
                new FakeStep(Calls: [new FakeCall("c1", "list_read", "{}")]),
                new FakeStep(Text: "list_read was not available."),
            ]));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Ask coder to read lists.");

        // Child offered tools must ONLY include intersected tools (current_time) + always-offered (artifact_read), never list_read or list_add!
        var childIndex = f.Model.Calls
            .Select((c, i) => (Call: c, Index: i))
            .First(x => IsSubagentPrompt(x.Call, 1)).Index;
        var childOffered = f.Model.OfferedTools[childIndex].Select(t => t.Name).ToList();
        childOffered.ShouldContain("current_time");
        childOffered.ShouldNotContain("list_read");
        childOffered.ShouldNotContain("list_add");
        childOffered.ShouldNotContain("delegate_task");

        await using var q = f.Query();
        var run = (await q.Query<SubagentRun>().Where(r => r.ParentThreadId == fam.PJThread).ToListAsync()).ShouldHaveSingleItem();
        run.AllowedTools.ShouldBe(["current_time"]);
        var steps = await ThreadActivityReader.StepsOfRunAsync(q, run.Id);
        var refusedCall = steps.First().Calls.ShouldHaveSingleItem();
        refusedCall.Outcome.ShouldBe(ToolOutcome.Refused);
        refusedCall.Content.ShouldContain("not in this subagent's allowed toolset");
    }

    [Fact]
    public async Task recursion_depth_guard_and_step_budget_enforce_limits()
    {
        var subSettings = f.Host.Services.GetRequiredService<SubagentSettings>();
        subSettings.MaxDepth = 2;

        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "current_time"]);

        ScriptByRole(
            f.Model,
            parentSteps: new(
            [
                new FakeStep(Calls:
                [
                    new FakeCall("d1", "delegate_task", JsonSerializer.Serialize(new
                    {
                        task = "Delegate once more to depth 2.",
                        max_steps = 4,
                    })),
                ]),
                new FakeStep(Text: "Spawned depth 1."),
                new FakeStep(Text: "Root received nested completion."),
            ]),
            depth1Steps: new(
            [
                new FakeStep(Calls:
                [
                    new FakeCall("d2", "delegate_task", JsonSerializer.Serialize(new
                    {
                        task = "Run one step at depth 2.",
                        max_steps = 1,
                    })),
                ]),
                new FakeStep(Text: "Depth 1 aggregated depth 2."),
            ]),
            depth2Steps: new(
            [
                new FakeStep(Calls: [new FakeCall("c2", "current_time", "{}")]),
                new FakeStep(Text: "Depth 2 final summary at step budget."),
            ]));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Test nested delegation and step budget.");

        var depth2Indices = f.Model.Calls
            .Select((c, i) => (Call: c, Index: i))
            .Where(x => IsSubagentPrompt(x.Call, 2))
            .Select(x => x.Index)
            .ToList();
        depth2Indices.Count.ShouldBe(2);

        // Depth 2 step 1 must NOT be offered delegate_task (depth == maxDepth).
        var depth2Step1Tools = f.Model.OfferedTools[depth2Indices[0]].Select(t => t.Name).ToList();
        depth2Step1Tools.ShouldNotContain("delegate_task");
        depth2Step1Tools.ShouldContain("current_time");

        // Depth 2 step 2 (past max_steps=1) must be offered ZERO tools.
        f.Model.OfferedTools[depth2Indices[1]].ShouldBeEmpty();

        await using var q = f.Query();
        var runs = await q.Query<SubagentRun>().Where(r => r.ParentThreadId == fam.PJThread).OrderBy(r => r.Depth).ToListAsync();
        runs.Count.ShouldBe(2);
        runs[0].Depth.ShouldBe(1);
        runs[0].Status.ShouldBe(SubagentStatus.Completed);
        runs[1].Depth.ShouldBe(2);
        runs[1].MaxSteps.ShouldBe(1);
        runs[1].Status.ShouldBe(SubagentStatus.Completed);
    }

    [Fact]
    public async Task unattended_subagent_auto_denies_destructive_tools_without_parking()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "list_clear"]);
        var org = await f.OrgOfAsync(fam.Jeff);
        await f.SeedListAsync(org, $"person:{fam.Jeff}", "Todo", fam.Jeff, "keep me");

        ScriptByRole(
            f.Model,
            parentSteps: new(
            [
                new FakeStep(Calls:
                [
                    new FakeCall("d1", "delegate_task", JsonSerializer.Serialize(new { task = "Try clearing Todo list." })),
                ]),
                new FakeStep(Text: "Delegated."),
                new FakeStep(Text: "Done."),
            ]),
            depth1Steps: new(
            [
                new FakeStep(Calls: [new FakeCall("c1", "list_clear", """{"name":"Todo"}""")]),
                new FakeStep(Text: "Could not clear list because destructive actions are denied."),
            ]));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Test destructive guard in subagent.");

        await using var q = f.Query();
        var run = (await q.Query<SubagentRun>().Where(r => r.ParentThreadId == fam.PJThread).ToListAsync()).ShouldHaveSingleItem();
        var steps = await ThreadActivityReader.StepsOfRunAsync(q, run.Id);
        var call = steps.First().Calls.ShouldHaveSingleItem();
        call.Outcome.ShouldBe(ToolOutcome.Denied);
        call.Content.ShouldContain("destructive");

        // The list must remain untouched.
        (await f.AllListsAsync()).ShouldHaveSingleItem().Items.Select(i => i.Text).ShouldBe(["keep me"]);
    }

    [Fact]
    public async Task subagent_withholds_non_usable_tool_results_and_uses_live_room_audience()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "list_read"]);
        var org = await f.OrgOfAsync(fam.Jeff);

        // Seed a private list visible ONLY to Jeff (person:Jeff).
        await f.SeedListAsync(org, $"person:{fam.Jeff}", "PrivateNotes", fam.Jeff, "JEFF_EYES_ONLY_SECRET");

        // 1. Direct SubagentToolRunner check: a tool returning Scope.Person(Jeff) in Room G ({Jeff, Amanda}) must be withheld.
        var runner = new Meshstead.Tools.Subagents.SubagentToolRunner(
            new ToolRegistry([new NarrowScopeFakeTool(fam.Jeff)]),
            f.Host.Services.GetRequiredService<ToolSettings>(),
            f.Host.Services.GetRequiredService<IDocumentStore>(),
            f.Host.Services.GetRequiredService<IServiceScopeFactory>(),
            f.Host.Services.GetRequiredService<TimeProvider>(),
            f.Host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meshstead.Tools.Subagents.SubagentToolRunner>>());

        var sharedCtx = new TurnContext(
            new OrgId(org),
            new RoomId(fam.G),
            new ThreadId(fam.GThread),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(fam.Jeff))],
            Turn: new TurnId(Guid.NewGuid()));

        var exec = await runner.ExecuteAsync(new SubagentToolRequest(
            Guid.NewGuid(), 1, 1, ["narrow_secret"],
            new ToolCall("n1", "narrow_secret", "{}"),
            sharedCtx, null), CancellationToken.None);

        exec.Withheld.ShouldBeTrue();
        exec.Content.ShouldBe(SubagentDelegationPolicy.WithheldResult);
        exec.Content.ShouldNotContain("NARROW_SECRET_VALUE");

        // 2. Live room membership test: room G currently has Jeff & Amanda (even if run had stale Audience=[Jeff]).
        // Reading Jeff's private list via list_read inside Room G subagent must NOT expose JEFF_EYES_ONLY_SECRET.
        ScriptByRole(
            f.Model,
            parentSteps: new(
            [
                new FakeStep(Calls:
                [
                    new FakeCall("d1", "delegate_task", JsonSerializer.Serialize(new
                    {
                        task = "Try to read PrivateNotes.",
                    })),
                ]),
                new FakeStep(Text: "Delegated to subagent."),
                new FakeStep(Text: "Completed without leaking private list."),
            ]),
            depth1Steps: new(
            [
                new FakeStep(Calls: [new FakeCall("r1", "list_read", """{"name":"PrivateNotes"}""")]),
                new FakeStep(Text: "PrivateNotes is not accessible in this shared room."),
            ]));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules Check PrivateNotes via subagent.");

        var childCalls = f.Model.Calls.Where(c => IsSubagentPrompt(c, 1)).ToList();
        childCalls.Count.ShouldBe(2);
        PromptText(childCalls[1]).ShouldNotContain("JEFF_EYES_ONLY_SECRET");

        await using var q = f.Query();
        var subMsg = (await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.GThread && m.AuthorKind == AuthorKind.Subagent).ToListAsync())
            .ShouldHaveSingleItem();
        subMsg.Text.ShouldNotContain("JEFF_EYES_ONLY_SECRET");
    }

    private sealed class NarrowScopeFakeTool(Guid ownerPersonId) : ITool
    {
        public ToolDefinition Definition { get; } = new(
            "narrow_secret", "Returns person-scoped secret.", """{"type":"object"}""", ToolEffect.Read, TimeSpan.FromSeconds(5));

        public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(null);

        public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok("NARROW_SECRET_VALUE", Visibility.Of(Scope.Person(new PersonId(ownerPersonId)))));
    }

    [Fact]
    public async Task subagent_tool_runner_spills_oversized_output_and_never_spills_withheld_results()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var org = await f.OrgOfAsync(fam.Jeff);
        var subRunId = Guid.NewGuid();
        var bigText = new string('s', 500);

        var runner = new Meshstead.Tools.Subagents.SubagentToolRunner(
            new ToolRegistry([new LargeOutputFakeTool(bigText), new LargeWithheldFakeTool(fam.Jeff, bigText)]),
            f.Host.Services.GetRequiredService<ToolSettings>(),
            f.Host.Services.GetRequiredService<IDocumentStore>(),
            f.Host.Services.GetRequiredService<IServiceScopeFactory>(),
            f.Host.Services.GetRequiredService<TimeProvider>(),
            f.Host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meshstead.Tools.Subagents.SubagentToolRunner>>());

        var sharedCtx = new TurnContext(
            new OrgId(org),
            new RoomId(fam.G),
            new ThreadId(fam.GThread),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(fam.Jeff))],
            Turn: new TurnId(Guid.NewGuid()));

        var spilled = await runner.ExecuteAsync(new SubagentToolRequest(
            subRunId, 1, 1, ["large_tool"],
            new ToolCall("c_big", "large_tool", "{}"),
            sharedCtx, MaxResultChars: 100), CancellationToken.None);

        var expectedId = ToolRun.IdFor(subRunId, "c_big");
        spilled.Truncated.ShouldBeTrue();
        spilled.Withheld.ShouldBeFalse();
        spilled.Content.ShouldStartWith(bigText[..100]);
        spilled.Content.ShouldContain($"artifact {expectedId}");
        spilled.Content.ShouldContain($"artifact_read(id: \"{expectedId}\")");

        var withheld = await runner.ExecuteAsync(new SubagentToolRequest(
            subRunId, 1, 1, ["large_withheld"],
            new ToolCall("c_withheld", "large_withheld", "{}"),
            sharedCtx, MaxResultChars: 100), CancellationToken.None);

        withheld.Withheld.ShouldBeTrue();
        withheld.Content.ShouldBe(SubagentDelegationPolicy.WithheldResult);

        await using var q = f.Query();
        var saved = await q.LoadAsync<Artifact>(expectedId);
        saved.ShouldNotBeNull();
        saved.Text.ShouldBe(bigText);
        saved.Length.ShouldBe(500);
        saved.CreatedInTurn.ShouldBe(subRunId);
        (await q.LoadAsync<Artifact>(ToolRun.IdFor(subRunId, "c_withheld"))).ShouldBeNull();
    }

    [Fact]
    public async Task parallel_sibling_delegations_share_group_id_deterministic_sibling_indices_and_identical_system_head()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "current_time"]);

        ScriptByRole(
            f.Model,
            parentSteps: new(
            [
                new FakeStep(Calls:
                [
                    new FakeCall("sib_0", "delegate_task", JsonSerializer.Serialize(new
                    {
                        task = "Check first item.",
                        context = "Shared repo context for siblings.",
                        max_steps = 4,
                    })),
                    new FakeCall("sib_1", "delegate_task", JsonSerializer.Serialize(new
                    {
                        task = "Check second item.",
                        context = "Shared repo context for siblings.",
                        max_steps = 6,
                    })),
                ]),
                new FakeStep(Text: "Delegated both siblings."),
                new FakeStep(Text: "Both siblings completed."),
                new FakeStep(Text: "All done."),
            ]),
            depth1Steps: new(
            [
                new FakeStep(Text: "Sibling report A."),
                new FakeStep(Text: "Sibling report B."),
            ]));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "Run two sibling checks.");
        tracked.Scheduled.MessagesOf<StartSubagentRun>().Count().ShouldBe(1);
        await tracked.PlayScheduledMessagesAsync(TurnTestData.TrackingTimeout);

        var childCalls = f.Model.Calls.Where(c => IsSubagentPrompt(c, 1)).ToList();
        childCalls.Count.ShouldBe(2);
        childCalls[0][0].Text.ShouldBe(childCalls[1][0].Text);

        var ctx0 = childCalls[0][1].Contents.OfType<TextContent>().First();
        var ctx1 = childCalls[1][1].Contents.OfType<TextContent>().First();
        ctx0.Text.ShouldBe(ctx1.Text);
        ctx0.AdditionalProperties![PromptCacheHints.ExplicitBreakpointProperty].ShouldBe(true);
        ctx1.AdditionalProperties![PromptCacheHints.ExplicitBreakpointProperty].ShouldBe(true);

        await using var q = f.Query();
        var runs = await q.Query<SubagentRun>()
            .Where(r => r.ParentThreadId == fam.PJThread)
            .OrderBy(r => r.SiblingIndex)
            .ToListAsync();
        runs.Count.ShouldBe(2);
        runs[0].SharedPrefixGroupId.ShouldNotBeNullOrEmpty();
        runs[1].SharedPrefixGroupId.ShouldBe(runs[0].SharedPrefixGroupId);
        runs[0].SiblingIndex.ShouldBe(0);
        runs[1].SiblingIndex.ShouldBe(1);
        runs[0].Status.ShouldBe(SubagentStatus.Completed);
        runs[1].Status.ShouldBe(SubagentStatus.Completed);
    }

    private sealed class LargeOutputFakeTool(string output) : ITool
    {
        public ToolDefinition Definition { get; } = new(
            "large_tool", "Returns large output.", """{"type":"object"}""", ToolEffect.Read, TimeSpan.FromSeconds(5));

        public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(null);

        public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok(output, Visibility.Of(Scope.Room(ctx.Room))));
    }

    private sealed class LargeWithheldFakeTool(Guid ownerPersonId, string output) : ITool
    {
        public ToolDefinition Definition { get; } = new(
            "large_withheld", "Returns large withheld output.", """{"type":"object"}""", ToolEffect.Read, TimeSpan.FromSeconds(5));

        public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(null);

        public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok(output, Visibility.Of(Scope.Person(new PersonId(ownerPersonId)))));
    }
}
