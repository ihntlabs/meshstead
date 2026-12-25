using System.Net;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Decisions;
using Meshstead.Memories;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class DecisionClassifierTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<JsonElement> GetAsAsync(Guid personId, string url)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Get.Url(url);
            s.StatusCodeShouldBe(200);
        });
        return await result.ReadAsJsonAsync<JsonElement>();
    }

    private async Task ConfigureJevAsync(Guid adminId, string apiKey = "ts_live_decision_key_1234567890", bool triage = true, bool route = true, bool gate = true)
    {
        f.Ha.Resolver.Answer("decisions.example.test", "93.184.216.34");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Put.Json(new
            {
                kind = DecisionClassifierSetting.Jev,
                url = "https://decisions.example.test/v1",
                apiKey,
                model = "jev-latest",
                timeoutMs = 1500,
                confidenceThreshold = 0.75,
                triageOptionalTurns = triage,
                routeModelComplexity = route,
                gateBackgroundLearners = gate,
            }).ToUrl("/api/admin/decision-classifier");
            s.StatusCodeShouldBe(204);
        });
    }

    private async Task<Family> WithRoutingAndAgentAsync(
        bool learns = false,
        string[]? tools = null,
        bool modelRoutingEnabled = true)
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
        agent.MemoryLearningOff = !learns;
        agent.ModelRouting = new ModelRoutingPolicy
        {
            Enabled = modelRoutingEnabled,
            EscalateOnComplexTask = true,
        };
        session.Store(agent);
        await session.SaveChangesAsync();
        return fam;
    }

    [Fact]
    public async Task admin_endpoints_enforce_auth_validation_ssrf_url_mutation_and_tool_parity()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        // Default is off
        var initial = await GetAsAsync(fam.Jeff, "/api/admin/decision-classifier");
        initial.GetProperty("kind").GetString().ShouldBe("off");
        initial.GetProperty("keySet").GetBoolean().ShouldBeFalse();

        // Non-admin gets 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/decision-classifier");
            s.StatusCodeShouldBe(403);
        });

        // SSRF blocked custom URL
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = DecisionClassifierSetting.Jev,
                url = "http://169.254.169.254/latest/meta-data",
                apiKey = "ts_live_decision_key_1234567890",
            }).ToUrl("/api/admin/decision-classifier");
            s.StatusCodeShouldBe(400);
        });

        // Save standalone Jev with key
        const string jevKey = "ts_live_decision_key_9876543210";
        await ConfigureJevAsync(fam.Jeff, jevKey);

        var saved = await GetAsAsync(fam.Jeff, "/api/admin/decision-classifier");
        saved.GetProperty("kind").GetString().ShouldBe("jev");
        saved.GetProperty("keySet").GetBoolean().ShouldBeTrue();
        saved.GetProperty("keyLast4").GetString().ShouldBe("3210");
        saved.ToString().ShouldNotContain(jevKey);

        // Stored key is registered in IKnownSecrets
        var secretSources = f.Host.Services.GetServices<IKnownSecrets>();
        var allSecrets = new List<string>();
        foreach (var src in secretSources)
            allSecrets.AddRange(await src.ListAsync(CancellationToken.None));
        allSecrets.ShouldContain(jevKey);

        // Stored-key URL-mutation guard refuses changing URL without re-entering key
        f.Ha.Resolver.Answer("evil.example.test", "93.184.216.35");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = DecisionClassifierSetting.Jev,
                url = "https://evil.example.test/v1",
                apiKey = (string?)null,
            }).ToUrl("/api/admin/decision-classifier");
            s.StatusCodeShouldBe(400);
        });

        // Test endpoint uses TestDecisionTransport and redacts key on error
        f.Decisions.Status(HttpStatusCode.Unauthorized, $"bad key {jevKey}");
        var failTest = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { kind = DecisionClassifierSetting.Jev, url = "https://decisions.example.test/v1" }).ToUrl("/api/admin/decision-classifier/test");
            s.StatusCodeShouldBe(200);
        });
        var failBody = await failTest.ReadAsJsonAsync<JsonElement>();
        failBody.GetProperty("ok").GetBoolean().ShouldBeFalse();
        failBody.GetProperty("error").GetString()!.ShouldNotContain(jevKey);
        failBody.GetProperty("error").GetString()!.ShouldContain("[redacted]");

        f.Decisions.Serve(TestDecisionTransport.DefaultNoulOkFixture(0.95, 0.96, "jev-1.16.0"));
        var okTest = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { kind = DecisionClassifierSetting.Jev, url = "https://decisions.example.test/v1" }).ToUrl("/api/admin/decision-classifier/test");
            s.StatusCodeShouldBe(200);
        });
        var okBody = await okTest.ReadAsJsonAsync<JsonElement>();
        okBody.GetProperty("ok").GetBoolean().ShouldBeTrue();
        okBody.GetProperty("sampleProbability").GetDouble().ShouldBe(0.95);

        // AdminInspectHarness & AdminManageCapabilities parity
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<Room>(fam.PJ)).ShouldNotBeNull().OrgId;
        var ctx = new TurnContext(new OrgId(orgId), new RoomId(fam.PJ), new ThreadId(fam.PJThread),
            new PersonId(fam.Jeff), new HashSet<PersonId> { new(fam.Jeff) }, new AgentId("jules"),
            null, [Initiators.Person(new PersonId(fam.Jeff))], new TurnId(Guid.NewGuid()));

        await using var scope = f.Host.Services.CreateAsyncScope();
        var inspectRes = await new AdminInspectHarnessTool().InvokeAsync(new ToolCall("i1", AdminInspectHarnessTool.Name, "{}"), ctx, scope.ServiceProvider, CancellationToken.None);
        inspectRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        using (var doc = JsonDocument.Parse(inspectRes.Content))
        {
            var dc = doc.RootElement.GetProperty("capabilities").GetProperty("decisionClassifier");
            dc.GetProperty("kind").GetString().ShouldBe("jev");
        }

        // Turn off via AdminManageCapabilitiesTool
        var capTool = new AdminManageCapabilitiesTool();
        // Also verify switching from Jev -> gemini-provider via AdminManageCapabilitiesTool resets model from jev-latest to gemini-decision-2
        const string geminiProviderKey = "AIzaSyGeminiProviderKey1234567890";
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = ProviderKinds.Gemini,
                baseUrl = "https://generativelanguage.googleapis.com/v1beta",
                apiKey = geminiProviderKey,
            }).ToUrl("/api/admin/providers/google");
            s.StatusCodeShouldBe(204);
        });
        await ConfigureJevAsync(fam.Jeff, jevKey);
        var switchRes = await capTool.InvokeAsync(
            new ToolCall("c0", AdminManageCapabilitiesTool.Name, """{"target":"decision_classifier","kind":"gemini-provider","provider":"google"}"""),
            ctx, scope.ServiceProvider, CancellationToken.None);
        switchRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var switchedView = await GetAsAsync(fam.Jeff, "/api/admin/decision-classifier");
        switchedView.GetProperty("kind").GetString().ShouldBe(DecisionClassifierSetting.GeminiProvider);
        switchedView.GetProperty("model").GetString().ShouldBe(DecisionClassifierSetting.DefaultGeminiModel);

        var offRes = await capTool.InvokeAsync(new ToolCall("c1", AdminManageCapabilitiesTool.Name, """{"target":"decision_classifier","kind":"off"}"""), ctx, scope.ServiceProvider, CancellationToken.None);
        offRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var afterOff = await GetAsAsync(fam.Jeff, "/api/admin/decision-classifier");
        afterOff.GetProperty("kind").GetString().ShouldBe("off");

        // Gemini-provider reuse: configure DecisionClassifierSetting.GeminiProvider and test reusing its key
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = DecisionClassifierSetting.GeminiProvider,
                provider = "google",
                model = "gemini-decision-2",
            }).ToUrl("/api/admin/decision-classifier");
            s.StatusCodeShouldBe(204);
        });

        f.Decisions.Serve(TestDecisionTransport.DefaultNoulOkFixture(0.88, 0.90, "gemini-decision-2"));
        var gpTest = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { kind = DecisionClassifierSetting.GeminiProvider, provider = "google" }).ToUrl("/api/admin/decision-classifier/test");
            s.StatusCodeShouldBe(200);
        });
        var gpBody = await gpTest.ReadAsJsonAsync<JsonElement>();
        gpBody.GetProperty("ok").GetBoolean().ShouldBeTrue();
        var sentGp = f.Decisions.Requests.Last();
        sentGp.Url.ShouldBe("https://generativelanguage.googleapis.com/v1beta/decisions");
        sentGp.Headers["x-goog-api-key"].ShouldBe(geminiProviderKey);
    }

    [Fact]
    public async Task optional_shared_room_turn_short_circuits_on_confident_quiet_and_fails_open_on_low_confidence()
    {
        var fam = await WithRoutingAndAgentAsync(modelRoutingEnabled: false);
        // Engage jules in GThread first so untagged messages trigger TurnMode.Optional
        f.Model.Script(new FakeStep("hi!"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        var callsBeforeTriage = f.Model.CreatedFor.Count;

        await ConfigureJevAsync(fam.Jeff, triage: true, route: false, gate: false);

        // 1. Confident quiet -> 0 LLM calls, TurnPassed("classifier-quiet")
        f.Decisions.Serve("""
            {
              "answers": {
                "should_respond": { "type": "noul", "noul": 0.05, "confidence": 0.92 }
              },
              "usage": { "input_tokens": 30, "output_tokens": 0 }
            }
            """);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "want to grab lunch after this?");

        f.Model.CreatedFor.Count.ShouldBe(callsBeforeTriage);
        var events1 = await f.ThreadEventsAsync(fam.GThread);
        events1.OfType<TurnPassed>().ShouldContain(p => p.Reason == DecisionEvaluators.QuietPassReason);

        // 2. Low confidence -> fails open to normal LLM call
        f.Decisions.Serve("""
            {
              "answers": {
                "should_respond": { "type": "noul", "noul": 0.42, "confidence": 0.55 }
              }
            }
            """);
        f.Model.Script(new FakeStep("happy to help!"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "can someone check the deploy?");

        f.Model.CreatedFor.Count.ShouldBe(callsBeforeTriage + 1);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldContain(m => m.Text == "happy to help!");

        // 3. Naming agent plainly bypasses optional triage even when classifier would say quiet
        f.Decisions.Serve("""
            {
              "answers": {
                "should_respond": { "type": "noul", "noul": 0.01, "confidence": 0.99 }
              }
            }
            """);
        f.Model.Script(new FakeStep("here is my thought"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "jules, what do you think?");

        f.Model.CreatedFor.Count.ShouldBe(callsBeforeTriage + 2);
        (await f.AgentMessagesAsync(fam.GThread)).ShouldContain(m => m.Text == "here is my thought");
    }

    [Fact]
    public async Task complex_classification_escalates_upfront_without_calling_primary_or_poisoning_skips_and_skips_off_record()
    {
        var fam = await WithRoutingAndAgentAsync(modelRoutingEnabled: true);
        await using var q = f.Query();
        var agent = (await q.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
        var primary = agent.Model;
        var backup = agent.Fallbacks[0].Model;

        await ConfigureJevAsync(fam.Jeff, triage: false, route: true, gate: false);

        f.Decisions.Serve("""
            {
              "answers": {
                "task_complexity": { "type": "choice", "choice": "complex", "confidence": 0.90 }
              },
              "usage": { "input_tokens": 45, "output_tokens": 0 }
            }
            """);
        f.Model.Script(new FakeStep("deep architectural response"), new FakeStep("off-record local response"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "design multi-region consensus");

        f.Model.CreatedFor.ShouldBe([("fake", backup)]);
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", primary).ShouldBeNull();
        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem().Reason.ShouldBe(FallbackReason.ClassifiedComplex);

        // Off-record thread must NEVER invoke decision classifier
        var reqCountBefore = f.Decisions.Requests.Count;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { offRecord = true }).ToUrl($"/api/threads/{fam.PJThread}/record");
            s.StatusCodeShouldBe(204);
        });
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "secret off-record question");

        f.Decisions.Requests.Count.ShouldBe(reqCountBefore);
        f.Model.CreatedFor.Last().ShouldBe(("fake", primary));
    }

    [Fact]
    public async Task classified_reasoning_effort_persists_across_multi_step_tool_turn()
    {
        var fam = await WithRoutingAndAgentAsync(tools: ["echo_tool"], modelRoutingEnabled: true);
        await ConfigureJevAsync(fam.Jeff, triage: false, route: true, gate: false);

        f.Decisions.Serve("""
            {
              "answers": {
                "task_complexity": { "type": "choice", "choice": "complex", "confidence": 0.91 }
              }
            }
            """);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"step1"}""")]),
            new FakeStep("done after tool"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "analyze and echo");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var resolved = events.OfType<TurnReasoningEffortResolved>().ShouldHaveSingleItem();
        resolved.Effort.ShouldBe(ReasoningEffort.High);

        await using var q = f.Query();
        var turn = await q.LoadAsync<TurnRecord>(resolved.TurnId);
        turn.ShouldNotBeNull();
        turn.ReasoningEffort.ShouldBe(ReasoningEffort.High);
        turn.Step.ShouldBe(2);
    }

    [Fact]
    public async Task memory_learner_and_skill_reviewer_skip_llm_on_confident_noop_and_advance_cursor()
    {
        var fam = await WithRoutingAndAgentAsync(learns: true, tools: ["memory_search", "skill_view", "skill_manage"], modelRoutingEnabled: false);
        await ConfigureJevAsync(fam.Jeff, triage: false, route: false, gate: true);

        // Run a normal turn so both LearnFromChat and ReviewSkills have a turn to process
        f.Model.Script(new FakeStep("Hello! Good morning."));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi jules");
        f.Model.CreatedFor.Count.ShouldBe(1);
        var llmCallsAfterTurn = f.Model.CreatedFor.Count;

        var turnId = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().Single().TurnId;
        var memQuiet = f.Host.Services.GetRequiredService<MemoryLearningSettings>().Quiet;
        var skillQuiet = f.Host.Services.GetRequiredService<SkillReviewSettings>().Quiet;
        f.Clock.Advance(memQuiet + skillQuiet + TimeSpan.FromMinutes(1));

        // 1. MemoryLearner gate says no lasting facts -> 0 LLM calls, MemoryLearning Done + UpToVersion advanced
        f.Decisions.Serve("""
            {
              "answers": {
                "has_lasting_facts": { "type": "noul", "noul": 0.04, "confidence": 0.94 }
              }
            }
            """);
        await f.Host.InvokeMessageAndWaitAsync(new LearnFromChat(fam.PJThread, turnId));
        f.Model.CreatedFor.Count.ShouldBe(llmCallsAfterTurn);

        await using (var q = f.Query())
        {
            var ml = await q.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(fam.PJThread, "jules"));
            ml.ShouldNotBeNull();
            ml.Outcome.ShouldBe(MemoryLearning.Done);
            ml.UpToVersion.ShouldBeGreaterThan(0);
        }

        // 2. SkillReviewer gate: second turn (agent spoke, person replies) normally triggers HasSomethingToLearn;
        // classifier says not worth review -> 0 LLM calls, SkillReview Done + UpToVersion advanced
        f.Model.Script(new FakeStep("You're welcome!"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "thanks!");
        var llmCallsBeforeReview = f.Model.CreatedFor.Count;
        var turn2Id = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().Last().TurnId;
        f.Clock.Advance(memQuiet + skillQuiet + TimeSpan.FromMinutes(1));

        f.Decisions.Serve("""
            {
              "answers": {
                "worth_skill_review": { "type": "noul", "noul": 0.06, "confidence": 0.91 }
              }
            }
            """);
        await f.Host.InvokeMessageAndWaitAsync(new ReviewSkills(fam.PJThread, turn2Id));
        f.Model.CreatedFor.Count.ShouldBe(llmCallsBeforeReview);

        await using (var q = f.Query())
        {
            var sr = await q.LoadAsync<SkillReview>(SkillReview.IdFor(fam.PJThread, "jules"));
            sr.ShouldNotBeNull();
            sr.Outcome.ShouldBe(SkillReview.Done);
            sr.UpToVersion.ShouldBeGreaterThan(0);
        }
    }
}
