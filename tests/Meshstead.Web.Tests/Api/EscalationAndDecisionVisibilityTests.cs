using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Decisions;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class EscalationAndDecisionVisibilityTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IDocumentStore Store => f.Host.DocumentStore();

    private async Task<JsonElement> GetAgentAsync(Guid person, string id = "jules")
    {
        var body = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url("/api/agents");
            s.StatusCodeShouldBe(200);
        })).ReadAsTextAsync();
        return JsonDocument.Parse(body).RootElement.EnumerateArray()
            .Single(a => a.GetProperty("id").GetString() == id)
            .Clone();
    }

    private async Task<Guid> StartTurnAndFinishAsync(Guid person, Guid thread, string text, string reply)
    {
        f.Model.Script(new FakeStep(reply));
        await f.PostAndWaitAsync(person, thread, text);
        var events = await f.ThreadEventsAsync(thread);
        return events.OfType<TurnStarted>().Last().TurnId;
    }

    [Fact]
    public async Task escalation_upgrade_migrates_routed_agents_idempotently_and_keeps_fallbacks()
    {
        var setup = await f.SetupOrgAsync();
        await f.CreateAgentAsync(setup.PersonId, id: "routed", displayName: "Routed");
        await f.CreateAgentAsync(setup.PersonId, id: "plain", displayName: "Plain");
        await f.CreateAgentAsync(setup.PersonId, id: "already", displayName: "Already");

        await using (var session = Store.LightweightSession())
        {
            var routed = (await session.LoadAsync<AgentDefinition>("routed"))!;
            routed.Fallbacks = [new ProviderChoice("fake", "esc-1"), new ProviderChoice("fake", "outage-2")];
            routed.EscalationModel = null;
            routed.ModelRouting = new ModelRoutingPolicy { Enabled = true };
            session.Store(routed);

            var plain = (await session.LoadAsync<AgentDefinition>("plain"))!;
            plain.Fallbacks = [new ProviderChoice("fake", "backup-only")];
            plain.EscalationModel = null;
            plain.ModelRouting = null;
            session.Store(plain);

            var already = (await session.LoadAsync<AgentDefinition>("already"))!;
            already.Fallbacks = [new ProviderChoice("fake", "outage-1")];
            already.EscalationModel = new ProviderChoice("fake", "explicit-esc");
            already.ModelRouting = new ModelRoutingPolicy { Enabled = true };
            session.Store(already);

            await session.SaveChangesAsync();
        }

        (await AgentEscalationUpgrade.RunAsync(Store, CancellationToken.None)).ShouldBe(1);

        await using (var q = f.Query())
        {
            var routed = (await q.LoadAsync<AgentDefinition>("routed"))!;
            routed.EscalationModel.ShouldBe(new ProviderChoice("fake", "esc-1"));
            routed.Fallbacks.ShouldBe([new ProviderChoice("fake", "esc-1"), new ProviderChoice("fake", "outage-2")]);

            var plain = (await q.LoadAsync<AgentDefinition>("plain"))!;
            plain.EscalationModel.ShouldBeNull();

            var already = (await q.LoadAsync<AgentDefinition>("already"))!;
            already.EscalationModel.ShouldBe(new ProviderChoice("fake", "explicit-esc"));
        }

        // Second run is a strict no-op.
        (await AgentEscalationUpgrade.RunAsync(Store, CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task create_update_clear_escalation_model_and_non_admin_list_privacy()
    {
        var setup = await f.SetupOrgAsync();
        var member = await f.AddPersonAsync(setup.PersonId, "Amanda");

        // Create agent with decoupled EscalationModel + ModelRouting and empty Fallbacks.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new
            {
                id = "scout",
                displayName = "Scout",
                soul = "Helpful",
                provider = "fake",
                model = "fast-1",
                fallbacks = Array.Empty<object>(),
                escalationModel = new { provider = "fake", model = " deep-1 " },
                modelRouting = new { enabled = true, escalateOnHighEffort = true },
            }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

        var adminDoc = await GetAgentAsync(setup.PersonId, "scout");
        adminDoc.GetProperty("fallbacks").GetArrayLength().ShouldBe(0);
        adminDoc.GetProperty("escalationModel").GetProperty("provider").GetString().ShouldBe("fake");
        adminDoc.GetProperty("escalationModel").GetProperty("model").GetString().ShouldBe("deep-1");
        adminDoc.GetProperty("hasEscalationModel").GetBoolean().ShouldBeTrue();
        adminDoc.GetProperty("escalationModelLabel").GetString().ShouldBe("deep-1");

        // Non-admin sees only safe summary fields (no escalationModel/provider/model/fallbacks/modelRouting/soul/tools).
        var memberDoc = await GetAgentAsync(member.PersonId, "scout");
        memberDoc.GetProperty("hasEscalationModel").GetBoolean().ShouldBeTrue();
        memberDoc.GetProperty("escalationModelLabel").GetString().ShouldBe("deep-1");
        memberDoc.TryGetProperty("escalationModel", out _).ShouldBeFalse();
        memberDoc.TryGetProperty("provider", out _).ShouldBeFalse();
        memberDoc.TryGetProperty("model", out _).ShouldBeFalse();
        memberDoc.TryGetProperty("fallbacks", out _).ShouldBeFalse();
        memberDoc.TryGetProperty("modelRouting", out _).ShouldBeFalse();
        memberDoc.TryGetProperty("soul", out _).ShouldBeFalse();
        memberDoc.TryGetProperty("tools", out _).ShouldBeFalse();

        // Updating EscalationModel writes an AgentAudit Updated row; repeating the same value does not.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new
            {
                displayName = "Scout",
                soul = "Helpful",
                provider = "fake",
                model = "fast-1",
                escalationModel = new { provider = "fake", model = "deep-2" },
            }).ToUrl("/api/agents/scout");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new
            {
                displayName = "Scout",
                soul = "Helpful",
                provider = "fake",
                model = "fast-1",
                escalationModel = new { provider = "fake", model = "deep-2" },
            }).ToUrl("/api/agents/scout");
            s.StatusCodeShouldBe(204);
        });

        await using (var q = f.Query())
        {
            var audits = await q.Query<AgentAudit>().Where(a => a.AgentId == "scout").ToListAsync();
            audits.Select(a => a.Kind).ShouldBe([AgentAuditKind.Updated]);
        }

        // Clearing EscalationModel while ModelRouting is enabled is refused.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new
            {
                displayName = "Scout",
                soul = "Helpful",
                provider = "fake",
                model = "fast-1",
                clearEscalationModel = true,
            }).ToUrl("/api/agents/scout");
            s.StatusCodeShouldBe(400);
        });

        // Disabling routing and clearing EscalationModel succeeds.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new
            {
                displayName = "Scout",
                soul = "Helpful",
                provider = "fake",
                model = "fast-1",
                modelRouting = new { enabled = false },
                clearEscalationModel = true,
            }).ToUrl("/api/agents/scout");
            s.StatusCodeShouldBe(204);
        });

        var clearedDoc = await GetAgentAsync(member.PersonId, "scout");
        clearedDoc.GetProperty("hasEscalationModel").GetBoolean().ShouldBeFalse();
        clearedDoc.TryGetProperty("escalationModelLabel", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task escalate_turn_enforces_refusal_order_succeeds_with_empty_fallbacks_and_is_idempotent()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var outsider = await f.AddPersonAsync(fam.Jeff, "Outsider");
        var primary = $"fast-{Guid.NewGuid():N}";
        var esc = $"deep-{Guid.NewGuid():N}";

        await using (var session = Store.LightweightSession())
        {
            var jules = (await session.LoadAsync<AgentDefinition>("jules"))!;
            jules.Provider = "fake";
            jules.Model = primary;
            jules.Fallbacks = [];
            jules.EscalationModel = null;
            session.Store(jules);
            await session.SaveChangesAsync();
        }

        var turnId = await StartTurnAndFinishAsync(fam.Jeff, fam.GThread, "@jules quick draft", "draft answer");

        // 1. Unauthenticated -> 401
        await f.Host.Scenario(s =>
        {
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{turnId}/escalate");
            s.StatusCodeShouldBe(401);
        });

        // 2. Outsider not in room -> 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider.PersonId);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{turnId}/escalate");
            s.StatusCodeShouldBe(404);
        });

        // 3. Non-speaker room member -> 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{turnId}/escalate");
            s.StatusCodeShouldBe(404);
        });

        // 4. Missing turn -> 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{Guid.NewGuid()}/escalate");
            s.StatusCodeShouldBe(404);
        });

        // 5. No escalation model configured -> 409
        var noEscRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{turnId}/escalate");
            s.StatusCodeShouldBe(409);
        });
        (await noEscRes.ReadAsTextAsync()).ShouldContain("No escalation model is configured for this agent.");

        // 6. Non-completed/non-failed turn -> 409
        var runningTurnId = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            var source = (await session.LoadAsync<TurnRecord>(turnId))!;
            session.Store(new TurnRecord
            {
                Id = runningTurnId,
                ThreadId = fam.GThread,
                Agent = "jules",
                TriggerMessageId = source.TriggerMessageId,
                Status = TurnStatus.Started,
            });
            await session.SaveChangesAsync();
        }
        var statusRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{runningTurnId}/escalate");
            s.StatusCodeShouldBe(409);
        });
        (await statusRes.ReadAsTextAsync()).ShouldContain("Only a completed or failed turn can be escalated.");

        // 7. Configure EscalationModel (with Fallbacks still EMPTY!) -> Happy path 202
        await using (var session = Store.LightweightSession())
        {
            var jules = (await session.LoadAsync<AgentDefinition>("jules"))!;
            jules.EscalationModel = new ProviderChoice("fake", esc);
            session.Store(jules);
            await session.SaveChangesAsync();
        }

        f.Model.Script(new FakeStep("escalated answer"));
        EscalateTurnAccepted? accepted1 = null;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/turns/{turnId}/escalate");
                s.StatusCodeShouldBe(202);
            });
            accepted1 = await res.ReadAsJsonAsync<EscalateTurnAccepted>();
        }));

        accepted1.ShouldNotBeNull();
        accepted1.TurnId.ShouldBe(TurnIds.ForEscalation(turnId).Value);
        f.Model.CreatedFor.Last().ShouldBe(("fake", esc));

        var messages = await f.AgentMessagesAsync(fam.GThread);
        messages.Last().Text.ShouldBe("escalated answer");
        messages.Last().Fallback.ShouldBe($"Escalated to {esc} from {primary}: retried with stronger model.");

        // 8. Idempotent duplicate POST returns same deterministic turnId and does not invoke model again.
        var callsBeforeDup = f.Model.CreatedFor.Count;
        var dupRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{turnId}/escalate");
            s.StatusCodeShouldBe(202);
        });
        var accepted2 = await dupRes.ReadAsJsonAsync<EscalateTurnAccepted>();
        accepted2!.TurnId.ShouldBe(accepted1.TurnId);
        f.Model.CreatedFor.Count.ShouldBe(callsBeforeDup);

        // 9. Already-escalated turn cannot be escalated again -> 409
        var alreadyRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{accepted1.TurnId}/escalate");
            s.StatusCodeShouldBe(409);
        });
        (await alreadyRes.ReadAsTextAsync()).ShouldContain("This turn already ran on the escalation model.");

        // 10. Archived room -> 409 for speaker
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/archive");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{turnId}/escalate");
            s.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task decision_classifier_recent_decisions_cap_auth_and_auto_effort_toggle()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Ha.Resolver.Answer("decisions.example.test", "93.184.216.34");

        // Default autoAdjustReasoningEffort is true.
        var initial = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/decision-classifier");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<JsonElement>();
        initial.GetProperty("autoAdjustReasoningEffort").GetBoolean().ShouldBeTrue();

        // Persist autoAdjustReasoningEffort = false.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = DecisionClassifierSetting.Jev,
                url = "https://decisions.example.test/v1",
                apiKey = "ts_live_decision_key_1234567890",
                model = "jev-latest",
                timeoutMs = 1500,
                confidenceThreshold = 0.75,
                autoAdjustReasoningEffort = false,
            }).ToUrl("/api/admin/decision-classifier");
            s.StatusCodeShouldBe(204);
        });

        var updated = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/decision-classifier");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<JsonElement>();
        updated.GetProperty("autoAdjustReasoningEffort").GetBoolean().ShouldBeFalse();

        // Auth checks on GET /api/admin/decision-classifier/recent: 401 unauthed, 403 member.
        await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/admin/decision-classifier/recent");
            s.StatusCodeShouldBe(401);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/decision-classifier/recent");
            s.StatusCodeShouldBe(403);
        });

        // Exercise live DecisionClassifierService Postgres round-trip and 200-row cap.
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<Room>(fam.PJ)).ShouldNotBeNull().OrgId;

        var classifier = f.Host.Services.GetRequiredService<IDecisionClassifier>();
        const string secretPrompt = "UNIQUE_PROMPT_NEVER_LOGGED_12345";
        var request = new DecisionRequest(
            secretPrompt,
            new Dictionary<string, DecisionQuestion>
            {
                ["should_respond"] = new NoulQuestion("Should the agent respond?"),
            },
            "optional-triage");

        // Pre-seed 199 rows so 2 live calls trigger pruning down to MaxPerOrg (200).
        var baseTime = f.Clock.GetUtcNow().AddMinutes(-300);
        await using (var session = Store.LightweightSession())
        {
            for (var i = 0; i < DecisionLogRecord.MaxPerOrg - 1; i++)
            {
                session.Store(new DecisionLogRecord
                {
                    Id = Guid.NewGuid(),
                    OrgId = orgId,
                    At = baseTime.AddSeconds(i),
                    Purpose = "seed",
                    Provider = "jev",
                    Model = "jev-latest",
                    Succeeded = true,
                    Verdict = $"seed-{i}",
                    Confidence = 0.8,
                    LatencyMs = 10,
                });
            }
            await session.SaveChangesAsync();
        }

        f.Decisions.Serve(TestDecisionTransport.DefaultNoulOkFixture(0.91, 0.92, "jev-latest"));
        await classifier.ClassifyAsync(orgId, request, CancellationToken.None);

        f.Clock.Advance(TimeSpan.FromSeconds(5));
        f.Decisions.Serve(TestDecisionTransport.DefaultNoulOkFixture(0.12, 0.88, "jev-latest"));
        await classifier.ClassifyAsync(orgId, request, CancellationToken.None);

        await using (var q = f.Query())
        {
            var count = await q.Query<DecisionLogRecord>().Where(r => r.OrgId == orgId).CountAsync();
            count.ShouldBe(DecisionLogRecord.MaxPerOrg);
        }

        var recentBody = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/decision-classifier/recent");
            s.StatusCodeShouldBe(200);
        })).ReadAsTextAsync();
        recentBody.ShouldNotContain(secretPrompt);

        var rows = JsonSerializer.Deserialize<List<DecisionLogRowView>>(recentBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        rows.Count.ShouldBe(AdminRecentDecisionsEndpoint.DefaultLimit);
        rows[0].Purpose.ShouldBe("optional-triage");
        rows[0].Succeeded.ShouldBeTrue();
        rows[0].Fault.ShouldBeNull();
        rows[0].Verdict.ShouldBe("no (0.12)");
        rows[1].Purpose.ShouldBe("optional-triage");
        rows[1].Verdict.ShouldBe("yes (0.91)");
    }
}
