using System.Text.Json;
using Marten;
using Meshstead.Advisors;
using Meshstead.Agent.Advisors;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.Advisors;
using Meshstead.Tools.CodeMode;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AdvisorAndSubagentTierTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private TurnSettings Settings => f.Host.Services.GetRequiredService<TurnSettings>();

    private static bool IsAdvisorPrompt(IList<ChatMessage> msgs) =>
        msgs.FirstOrDefault()?.Text?.Contains("read-only senior technical advisor", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsSubagentPrompt(IList<ChatMessage> msgs) =>
        msgs.FirstOrDefault()?.Text?.Contains("## Subagent execution", StringComparison.Ordinal) == true;

    [Fact]
    public void di_resolves_real_advisor_service_and_catalog_exposes_ask_advisor_and_code_mode_blocks_it()
    {
        var advisor = f.Host.Services.GetRequiredService<IAdvisorService>();
        advisor.ShouldBeOfType<AdvisorService>();

        var catalog = f.Host.Services.GetRequiredService<IToolCatalog>();
        var def = catalog.All.FirstOrDefault(t => t.Name == AskAdvisorTool.Name);
        def.ShouldNotBeNull();
        def!.Effect.ShouldBe(ToolEffect.Read);
        def.Group.ShouldBe(ToolGroups.Orchestration);

        CodeModeToolPolicy.HardBlockedTools.ShouldContain(AskAdvisorTool.Name);
    }

    [Fact]
    public async Task put_agent_persists_model_routing_use_advisor_before_escalation()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var primary = $"local-{Guid.NewGuid():N}";
        var esc = $"esc-{Guid.NewGuid():N}";

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Provider = "fake";
            agent.Model = primary;
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                displayName = "Jules",
                soul = "Helpful",
                provider = "fake",
                model = primary,
                tools = Array.Empty<string>(),
                fallbacks = Array.Empty<object>(),
                escalationModel = new { provider = "fake", model = esc },
                modelRouting = new
                {
                    enabled = true,
                    escalateOnHighEffort = false,
                    escalateOnDoomLoop = true,
                    escalateOnVerificationFailure = true,
                    escalateOnContextOverflow = false,
                    escalateOnComplexTask = false,
                    useAdvisorBeforeEscalation = true,
                },
            }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });

        await using var q = f.Host.DocumentStore().QuerySession();
        var updated = (await q.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
        updated.EscalationModel.ShouldBe(new ProviderChoice("fake", esc));
        updated.ModelRouting.ShouldNotBeNull();
        updated.ModelRouting!.Enabled.ShouldBeTrue();
        updated.ModelRouting.UseAdvisorBeforeEscalation.ShouldBeTrue();
    }

    [Fact]
    public async Task ask_advisor_tool_enforces_three_call_per_turn_cap_against_real_marten()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [AskAdvisorTool.Name]);
        var esc = $"advisor-{Guid.NewGuid():N}";
        Guid orgId;
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            orgId = agent.OrgId;
            agent.EscalationModel = new ProviderChoice("fake", esc);
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        var advisorCount = 0;
        var primaryQueue = new Queue<FakeStep>(
        [
            new FakeStep(Calls: [new FakeCall("a1", "ask_advisor", """{"question":"Q1"}""")]),
            new FakeStep(Calls: [new FakeCall("a2", "ask_advisor", """{"question":"Q2"}""")]),
            new FakeStep(Calls: [new FakeCall("a3", "ask_advisor", """{"question":"Q3"}""")]),
            new FakeStep(Calls: [new FakeCall("a4", "ask_advisor", """{"question":"Q4 should be capped"}""")]),
            new FakeStep("done after cap"),
        ]);

        f.Model.ChooseStep = (msgs, _) =>
        {
            if (IsAdvisorPrompt(msgs))
            {
                advisorCount++;
                return new FakeStep($"Advice #{advisorCount}");
            }
            return primaryQueue.Count > 0 ? primaryQueue.Dequeue() : new FakeStep("fallback");
        };

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "consult advisor four times");

        advisorCount.ShouldBe(3);

        await using var q = f.Host.DocumentStore().QuerySession();
        var bgCalls = await q.Query<BackgroundProviderCallRecord>()
            .Where(c => c.OrgId == orgId && c.Purpose == "advisor:tool")
            .ToListAsync();
        bgCalls.Count.ShouldBe(3);
        bgCalls.All(c => c.Provider == "fake" && c.Model == esc).ShouldBeTrue();

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var completed = events.OfType<ToolCallCompleted>().OrderBy(c => c.Step).ToList();
        completed.Count.ShouldBe(4);
        completed[0].Outcome.ShouldBe(ToolOutcome.Succeeded);
        completed[1].Outcome.ShouldBe(ToolOutcome.Succeeded);
        completed[2].Outcome.ShouldBe(ToolOutcome.Succeeded);
        completed[3].Outcome.ShouldBe(ToolOutcome.Failed);
        completed[3].Content.ShouldContain("3");
    }

    [Fact]
    public async Task harness_doom_loop_interjection_fires_once_keeps_primary_and_escalates_on_circuit_break()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["echo_tool"]);
        var primary = $"local-{Guid.NewGuid():N}";
        var esc = $"esc-{Guid.NewGuid():N}";
        Settings.DoomLoopNudgeThreshold = 2;
        Settings.DoomLoopBreakThreshold = 3;

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Provider = "fake";
            agent.Model = primary;
            agent.EscalationModel = new ProviderChoice("fake", esc);
            agent.ModelRouting = new ModelRoutingPolicy { Enabled = true, UseAdvisorBeforeEscalation = true };
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        var advisorCalls = 0;
        var primarySteps = new Queue<FakeStep>(
        [
            new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"same"}""")]),
            new FakeStep(Calls: [new FakeCall("c2", "echo_tool", """{"text":"same"}""")]),
            new FakeStep(Calls: [new FakeCall("c3", "echo_tool", """{"text":"same"}""")]),
            new FakeStep("recovered by escalation"),
        ]);

        f.Model.ChooseStep = (msgs, _) =>
        {
            if (IsAdvisorPrompt(msgs))
            {
                advisorCalls++;
                return new FakeStep("Stop echoing the same text and inspect the input.");
            }
            return primarySteps.Count > 0 ? primarySteps.Dequeue() : new FakeStep("fallback");
        };

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "repeat tool");

        advisorCalls.ShouldBe(1);
        var events = await f.ThreadEventsAsync(fam.PJThread);
        var turnStarted = events.OfType<TurnStarted>().ShouldHaveSingleItem();
        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var turn = (await q.LoadAsync<TurnRecord>(turnStarted.TurnId)).ShouldNotBeNull();
            turn.AdvisorInterjected.ShouldBeTrue();
            turn.LastAdvisorGuidance.ShouldBeNull();
        }
        events.OfType<TurnStepDecided>().Single(e => e.AdvisorInterjected)
            .AdvisorGuidance.ShouldBe("Stop echoing the same text and inspect the input.");

        // Verify primary received the advisor guidance note BEFORE escalating on circuit break.
        f.Model.Calls.Any(c => !IsAdvisorPrompt(c) && c.TailText().Contains("## Advisor guidance\nStop echoing the same text")).ShouldBeTrue();

        var switched = events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem();
        switched.Reason.ShouldBe(FallbackReason.DoomLoop);
        switched.Escalated.ShouldBeTrue();
        f.Model.CreatedFor.Last().ShouldBe(("fake", esc));
    }

    [Fact]
    public async Task harness_verification_nudge_interjection_fires_once_keeps_primary_and_escalates_on_second_failure()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["write_file", "terminal"]);
        f.Sandbox.BeforeCommand = (_, _) => Task.CompletedTask;
        var primary = $"local-{Guid.NewGuid():N}";
        var esc = $"esc-{Guid.NewGuid():N}";

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Provider = "fake";
            agent.Model = primary;
            agent.EscalationModel = new ProviderChoice("fake", esc);
            agent.ModelRouting = new ModelRoutingPolicy { Enabled = true, UseAdvisorBeforeEscalation = true };
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        var advisorCalls = 0;
        var modelSteps = new Queue<FakeStep>(
        [
            new FakeStep(Calls: [new FakeCall("w1", "write_file", """{"path":"src/App.cs","content":"class App {}"}""")]),
            new FakeStep("done without testing"),
            new FakeStep("still skipping tests"),
            new FakeStep(Calls: [new FakeCall("t1", "terminal", """{"command":"dotnet test"}""")]),
            new FakeStep("verified by escalation"),
        ]);

        f.Model.ChooseStep = (msgs, _) =>
        {
            if (IsAdvisorPrompt(msgs))
            {
                advisorCalls++;
                return new FakeStep("Run dotnet test before finalizing.");
            }
            return modelSteps.Count > 0 ? modelSteps.Dequeue() : new FakeStep("fallback");
        };

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "implement App");

        advisorCalls.ShouldBe(1);
        var events = await f.ThreadEventsAsync(fam.PJThread);
        var turnStarted = events.OfType<TurnStarted>().ShouldHaveSingleItem();
        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var turn = (await q.LoadAsync<TurnRecord>(turnStarted.TurnId)).ShouldNotBeNull();
            turn.AdvisorInterjected.ShouldBeTrue();
            turn.LastAdvisorGuidance.ShouldBe("Run dotnet test before finalizing.");
        }

        f.Model.Calls.Any(c => !IsAdvisorPrompt(c) && c.TailText().Contains("## Advisor guidance\nRun dotnet test before finalizing.")).ShouldBeTrue();

        var switched = events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem();
        switched.Reason.ShouldBe(FallbackReason.VerificationFailed);
        switched.Escalated.ShouldBeTrue();
        f.Model.CreatedFor.Last().ShouldBe(("fake", esc));
    }

    [Fact]
    public async Task harness_verification_advisor_works_in_advisor_only_mode_and_clears_after_passing_check()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["write_file", "terminal"]);
        var commandAttempt = 0;
        f.Sandbox.BeforeCommand = (_, _) => Task.CompletedTask;
        f.Sandbox.OnRun = (_, _) => new Meshstead.Sandbox.Protocol.RunResult(
            ++commandAttempt == 1 ? 1 : 0, "", "", Meshstead.Sandbox.Protocol.RunEnd.Exited, false);

        var primary = $"local-{Guid.NewGuid():N}";
        var esc = $"esc-{Guid.NewGuid():N}";

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Provider = "fake";
            agent.Model = primary;
            agent.EscalationModel = new ProviderChoice("fake", esc);
            agent.ModelRouting = new ModelRoutingPolicy
            {
                Enabled = true,
                EscalateOnHighEffort = false,
                EscalateOnDoomLoop = false,
                EscalateOnVerificationFailure = false,
                EscalateOnContextOverflow = false,
                EscalateOnComplexTask = false,
                UseAdvisorBeforeEscalation = true,
            };
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        var advisorCalls = 0;
        var modelSteps = new Queue<FakeStep>(
        [
            new FakeStep(Calls: [new FakeCall("w1", "write_file", """{"path":"src/App.cs","content":"class App {}"}""")]),
            new FakeStep(Calls: [new FakeCall("t1", "terminal", """{"command":"dotnet test"}""")]),
            new FakeStep("attempting to finish after failed test"),
            new FakeStep(Calls: [new FakeCall("t2", "terminal", """{"command":"dotnet test"}""")]),
            new FakeStep("all green and verified"),
        ]);

        f.Model.ChooseStep = (msgs, _) =>
        {
            if (IsAdvisorPrompt(msgs))
            {
                advisorCalls++;
                return new FakeStep("Fix the failing test and re-run dotnet test.");
            }
            return modelSteps.Count > 0 ? modelSteps.Dequeue() : new FakeStep("fallback");
        };

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "implement and verify App");

        advisorCalls.ShouldBe(1);
        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnProviderSwitched>().ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();

        var primaryPrompts = f.Model.Calls.Where(c => !IsAdvisorPrompt(c)).ToList();
        primaryPrompts.Count.ShouldBe(5);
        // Step 4 (follow-up after Site B interjection) MUST receive the advisor guidance.
        primaryPrompts[3].TailText().ShouldContain("## Advisor guidance\nFix the failing test and re-run dotnet test.");
        // Step 5 (final completion after passing exit 0) MUST NOT still contain stale advisor guidance.
        primaryPrompts[4].TailText().ShouldNotContain("## Advisor guidance");
    }

    [Fact]
    public async Task subagent_model_tier_escalation_uses_escalation_model_and_falls_back_when_unset()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "current_time"]);
        var primary = $"local-{Guid.NewGuid():N}";
        var esc = $"esc-{Guid.NewGuid():N}";

        Guid orgId;
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            orgId = agent.OrgId;
            agent.Provider = "fake";
            agent.Model = primary;
            agent.EscalationModel = new ProviderChoice("fake", esc);
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        var parentQueue = new Queue<FakeStep>(
        [
            new FakeStep(Calls:
            [
                new FakeCall("d1", "delegate_task", JsonSerializer.Serialize(new
                {
                    task = "Perform complex analysis.",
                    model_tier = "escalation",
                    max_steps = 3,
                })),
            ]),
            new FakeStep("Delegated to escalation tier."),
            new FakeStep("Got escalation result."),
        ]);
        var childQueue = new Queue<FakeStep>(
        [
            new FakeStep("Deep analysis complete."),
        ]);

        f.Model.ChooseStep = (msgs, _) => IsSubagentPrompt(msgs)
            ? (childQueue.Count > 0 ? childQueue.Dequeue() : new FakeStep("child done"))
            : (parentQueue.Count > 0 ? parentQueue.Dequeue() : new FakeStep("parent done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "delegate with escalation tier");

        f.Model.CreatedFor.ShouldContain(("fake", esc));

        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var runs = await q.Query<SubagentRun>().Where(r => r.OrgId == orgId).ToListAsync();
            var run = runs.ShouldHaveSingleItem();
            run.ModelTier.ShouldBe(SubagentModelTier.Escalation);
            run.Status.ShouldBe(SubagentStatus.Completed);
        }

        // Now clear EscalationModel and verify graceful fallback to primary model.
        await f.ResetAsync();
        var fam2 = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "current_time"]);
        var primary2 = $"local-{Guid.NewGuid():N}";
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Provider = "fake";
            agent.Model = primary2;
            agent.EscalationModel = null;
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        var parentQueue2 = new Queue<FakeStep>(
        [
            new FakeStep(Calls:
            [
                new FakeCall("d2", "delegate_task", JsonSerializer.Serialize(new
                {
                    task = "Check status without escalation model.",
                    model_tier = "escalation",
                    max_steps = 3,
                })),
            ]),
            new FakeStep("Delegated with fallback notice."),
            new FakeStep("Got primary fallback result."),
        ]);
        var childQueue2 = new Queue<FakeStep>([new FakeStep("Primary handled it.")]);

        f.Model.ChooseStep = (msgs, _) => IsSubagentPrompt(msgs)
            ? (childQueue2.Count > 0 ? childQueue2.Dequeue() : new FakeStep("child done"))
            : (parentQueue2.Count > 0 ? parentQueue2.Dequeue() : new FakeStep("parent done"));

        await f.PostAndWaitAsync(fam2.Jeff, fam2.PJThread, "delegate escalation without configured model");

        f.Model.CreatedFor.All(c => c == ("fake", primary2)).ShouldBeTrue();
    }
}
