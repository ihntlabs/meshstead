using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ModelRoutingTurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private TurnSettings Settings => f.Host.Services.GetRequiredService<TurnSettings>();

    private async Task<(Family Fam, string Primary, string Backup)> WithRoutingAsync(
        ModelRoutingPolicy? routing = null,
        string[]? tools = null)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: tools);
        var primary = $"local-{Guid.NewGuid():N}";
        var backup = $"frontier-{Guid.NewGuid():N}";
        await using var session = f.Host.DocumentStore().LightweightSession();
        var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
        agent.Provider = "fake";
        agent.Model = primary;
        agent.Fallbacks = [new ProviderChoice("fake", backup)];
        agent.EscalationModel = new ProviderChoice("fake", backup);
        agent.ModelRouting = routing ?? new ModelRoutingPolicy { Enabled = true };
        session.Store(agent);
        await session.SaveChangesAsync();
        return (fam, primary, backup);
    }

    private async Task PostWithEffortAsync(Guid person, Guid thread, string text, ReasoningEffort? effort) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Post.Json(new { text, reasoningEffort = effort }).ToUrl($"/api/threads/{thread}/messages");
                s.StatusCodeShouldBe(202);
            })));

    [Fact]
    public async Task high_effort_escalates_for_that_turn_without_poisoning_primary_for_next_turn()
    {
        var (fam, primary, backup) = await WithRoutingAsync();
        f.Model.Script(new FakeStep("deep answer"), new FakeStep("fast local answer"));

        await PostWithEffortAsync(fam.Jeff, fam.PJThread, "analyze architecture", ReasoningEffort.High);

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var switched = events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem();
        switched.Reason.ShouldBe(FallbackReason.HighEffort);
        f.Model.CreatedFor.ShouldBe([("fake", backup)]);
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", primary).ShouldBeNull();

        var firstReply = (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem();
        firstReply.Fallback.ShouldBe($"Escalated to {backup} from {primary}: high reasoning effort requested.");

        // Next normal turn must still run on the local primary model.
        await PostWithEffortAsync(fam.Jeff, fam.PJThread, "quick question", effort: null);
        f.Model.CreatedFor.ShouldBe([("fake", backup), ("fake", primary)]);
    }

    [Fact]
    public async Task doom_loop_escalates_to_clean_fallback_and_next_turn_returns_to_primary()
    {
        var (fam, primary, backup) = await WithRoutingAsync(tools: ["echo_tool"]);
        Settings.DoomLoopNudgeThreshold = 2;
        Settings.DoomLoopBreakThreshold = 3;

        // Primary repeats the exact same call 3 times -> triggers DoomLoop circuit break -> escalates to backup with tools enabled.
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"same"}""")]),
            new FakeStep(Calls: [new FakeCall("c2", "echo_tool", """{"text":"same"}""")]),
            new FakeStep(Calls: [new FakeCall("c3", "echo_tool", """{"text":"same"}""")]),
            new FakeStep("recovered by frontier"),
            new FakeStep("local again"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "do work");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem().Reason.ShouldBe(FallbackReason.DoomLoop);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        f.Model.CreatedFor.Last().ShouldBe(("fake", backup));
        f.Model.OfferedTools[^1].Select(t => t.Name).ShouldContain("echo_tool");
        f.Model.Calls[^1].TailText().ShouldContain("## Escalation handoff");
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", primary).ShouldBeNull();

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "next turn");
        f.Model.CreatedFor.Last().ShouldBe(("fake", primary));
    }

    [Fact]
    public async Task unverified_code_edit_after_nudge_escalates_to_fallback()
    {
        var (fam, primary, backup) = await WithRoutingAsync(tools: ["write_file", "terminal"]);
        f.Sandbox.BeforeCommand = (_, _) => Task.CompletedTask;

        // Step 1: primary writes code; Step 2: primary tries to finish -> VerificationNudge;
        // Step 3: primary STILL tries to finish without running terminal -> VerificationFailed escalation;
        // Step 4: fallback runs terminal (exit 0); Step 5: fallback finishes.
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("w1", "write_file", """{"path":"src/App.cs","content":"class App {}"}""")]),
            new FakeStep("done without testing"),
            new FakeStep("still not testing"),
            new FakeStep(Calls: [new FakeCall("t1", "terminal", """{"command":"dotnet test"}""")]),
            new FakeStep("verified and done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "implement App");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem().Reason.ShouldBe(FallbackReason.VerificationFailed);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        f.Model.CreatedFor[^1].ShouldBe(("fake", backup));
        var reply = (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem();
        reply.Text.ShouldBe("verified and done");
        reply.Fallback.ShouldBe($"Escalated to {backup} from {primary}: verification check failed.");
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", primary).ShouldBeNull();
    }

    [Fact]
    public async Task failing_verification_command_after_code_edit_escalates_to_fallback()
    {
        var (fam, primary, backup) = await WithRoutingAsync(tools: ["write_file", "terminal"]);
        var runs = 0;
        f.Sandbox.OnRun = (_, _) =>
        {
            var code = ++runs == 1 ? 1 : 0;
            return new RunResult(code, code == 0 ? "Passed" : "", code == 0 ? "" : "FAIL", RunEnd.Exited, false);
        };

        // Primary writes code, runs terminal (exit 1), tries to finalize anyway -> VerificationFailed escalation;
        // Fallback runs terminal (exit 0) and finishes.
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("w1", "write_file", """{"path":"src/App.cs","content":"broken"}""")]),
            new FakeStep(Calls: [new FakeCall("t1", "terminal", """{"command":"dotnet test"}""")]),
            new FakeStep("ignore failure"),
            new FakeStep(Calls: [new FakeCall("t2", "terminal", """{"command":"dotnet test"}""")]),
            new FakeStep("fixed and verified"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "fix App");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem().Reason.ShouldBe(FallbackReason.VerificationFailed);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        f.Model.CreatedFor[^1].ShouldBe(("fake", backup));
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", primary).ShouldBeNull();
    }

    [Fact]
    public async Task context_overflow_after_compaction_escalates_when_enabled()
    {
        var (fam, primary, backup) = await WithRoutingAsync();
        await f.SetContextWindowAsync(1_000);
        f.Model.ReportedWindows[backup] = 200_000;
        await f.SeedLongAsync(fam.GThread, fam.Jeff);

        // compactFirst triggers CompactThread first (consumes SUMMARY);
        // Step 1 (Compacted=true): primary overflows -> ContextOverflow escalation;
        // Step 1 (on backup): answers cleanly.
        f.Model.Script(
            new FakeStep("SUMMARY", InputTokens: 900, OutputTokens: 40),
            new FakeStep(Throw: new ProviderException("context length exceeded", ErrorDecision.Compress, 400)),
            new FakeStep("answered on larger window"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules summarize all of this");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem().Reason.ShouldBe(FallbackReason.ContextOverflow);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        f.Model.CreatedFor[^1].ShouldBe(("fake", backup));
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", primary).ShouldBeNull();
    }

    [Fact]
    public async Task disabled_routing_preserves_legacy_behavior()
    {
        var (fam, primary, _) = await WithRoutingAsync(routing: new ModelRoutingPolicy { Enabled = false });
        f.Model.Script(new FakeStep("local answered even at high effort"));

        await PostWithEffortAsync(fam.Jeff, fam.PJThread, "analyze", ReasoningEffort.High);

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnProviderSwitched>().ShouldBeEmpty();
        f.Model.CreatedFor.ShouldBe([("fake", primary)]);
    }

    [Fact]
    public async Task admin_tools_configure_and_inspect_model_routing()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<Room>(fam.PJ)).ShouldNotBeNull().OrgId;

        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(fam.PJ),
            new ThreadId(fam.PJThread),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new(fam.Jeff) },
            new AgentId("jules"),
            null,
            [Initiators.Person(new PersonId(fam.Jeff))],
            new TurnId(Guid.NewGuid()));

        await using var scope = f.Host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var manage = new AdminManageAgentTool();
        var invalidNeed = await manage.ApprovalNeededAsync(
            new ToolCall("c0", AdminManageAgentTool.Name, """{"action":"update","id":"jules","fallbacks":[],"model_routing":{"enabled":true}}"""),
            ctx, sp, CancellationToken.None);
        invalidNeed.ShouldNotBeNull().Failure.ShouldNotBeNull().ShouldContain("requires an escalation model");

        var validArgs = """
            {
              "action": "update",
              "id": "jules",
              "escalation_model": {"provider":"fake","model":"frontier-model"},
              "model_routing": {
                "enabled": true,
                "escalate_on_high_effort": true,
                "escalate_on_doom_loop": false,
                "escalate_on_verification_failure": true,
                "escalate_on_context_overflow": true
              }
            }
            """;
        var validNeed = await manage.ApprovalNeededAsync(
            new ToolCall("c1", AdminManageAgentTool.Name, validArgs),
            ctx, sp, CancellationToken.None);
        validNeed.ShouldNotBeNull().Failure.ShouldBeNull();
        validNeed.Reason.ShouldContain("verification-gated escalation enabled");

        var manageRes = await manage.InvokeAsync(
            new ToolCall("c1", AdminManageAgentTool.Name, validArgs),
            ctx, sp, CancellationToken.None);
        manageRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        var inspect = new AdminInspectHarnessTool();
        var inspectRes = await inspect.InvokeAsync(
            new ToolCall("c2", AdminInspectHarnessTool.Name, "{}"),
            ctx, sp, CancellationToken.None);
        inspectRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        using var doc = JsonDocument.Parse(inspectRes.Content);
        var jules = doc.RootElement.GetProperty("agents").EnumerateArray()
            .Single(a => a.GetProperty("id").GetString() == "jules");
        jules.GetProperty("escalationModel").GetProperty("model").GetString().ShouldBe("frontier-model");
        var mr = jules.GetProperty("modelRouting");
        mr.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        mr.GetProperty("escalateOnDoomLoop").GetBoolean().ShouldBeFalse();
        mr.GetProperty("escalateOnVerificationFailure").GetBoolean().ShouldBeTrue();
    }
}
