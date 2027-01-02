using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Agent.Boards;
using Meshstead.Agent.Subagents;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Jobs;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.Advisors;
using Meshstead.Tools.Subagents;
using Meshstead.Voice;
using Meshstead.Web.ApiKeys;
using Meshstead.Web.Boards;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class SpendCapEnforcementTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private async Task PutGovernanceAsync(
        Guid admin,
        decimal? dailyOrgCapUsd = null,
        decimal? monthlyOrgCapUsd = null,
        decimal? monthlyPerPersonCapUsd = null,
        int alertThresholdPercent = 80,
        bool enforceHardCaps = true,
        object[]? overrides = null)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                dailyOrgCapUsd,
                monthlyOrgCapUsd,
                monthlyPerPersonCapUsd,
                alertThresholdPercent,
                enforceHardCaps,
                overrides = overrides ??
                [
                    new { provider = "fake", model = "m", inputPerMillionUsd = 10.0m, cachedInputPerMillionUsd = 1.0m, outputPerMillionUsd = 20.0m },
                ],
            }).ToUrl("/api/admin/cost-governance");
            s.StatusCodeShouldBe(200);
        });
    }

    private async Task SeedCallAsync(
        Guid orgId,
        Guid threadId,
        Guid? personId,
        string provider,
        string model,
        long inputTokens,
        long outputTokens = 0,
        DateTimeOffset? at = null,
        string agent = "jules")
    {
        await using var s = f.Host.DocumentStore().LightweightSession();
        s.Store(new ProviderCallRecord
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            ThreadId = threadId,
            TurnId = Guid.NewGuid(),
            PersonId = personId,
            PersonResolved = true,
            Agent = agent,
            Purpose = "turn",
            Provider = provider,
            Model = model,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CachedInputTokens = 0,
            At = at ?? f.Clock.GetUtcNow(),
        });
        await s.SaveChangesAsync();
    }

    private async Task<string> CreateApiKeyAsync(Guid personId, string defaultAgentId = "jules")
    {
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Json(new CreateApiKey("SpendCap Test Key", defaultAgentId)).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(HttpStatusCode.Created);
        });
        var created = await res.ReadAsJsonAsync<ApiKeyCreated>();
        return created!.Key;
    }

    [Fact]
    public async Task put_cost_governance_rejects_enforce_hard_caps_without_any_cap()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                alertThresholdPercent = 80,
                enforceHardCaps = true,
            }).ToUrl("/api/admin/cost-governance");
            s.StatusCodeShouldBe(400);
        });

        (await res.ReadAsTextAsync()).ShouldContain("Set at least one daily or monthly USD cap");
    }

    private async Task<(Guid RoomId, Guid ThreadId)> AmandaPrivateAsync(Family fam)
    {
        var roomId = await f.PrivateRoomAsync(fam.Amanda);
        var threadId = await f.StartThreadAsync(fam.Amanda, roomId);
        return (roomId, threadId);
    }

    private Task TrackAsync(Func<IMessageContext, Task> action) =>
        f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync(action);

    [Fact]
    public async Task default_alert_only_mode_still_allows_paid_turns_and_v1_chat_completions()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var (_, paThread) = await AmandaPrivateAsync(fam);
        await SeedCallAsync(orgId, fam.PJThread, fam.Amanda, "fake", "m", inputTokens: 2_000_000); // $20

        await PutGovernanceAsync(
            fam.Jeff,
            dailyOrgCapUsd: 5m,
            monthlyOrgCapUsd: 10m,
            monthlyPerPersonCapUsd: 5m,
            enforceHardCaps: false);

        f.Model.Script(new FakeStep("still allowed in alert-only mode"));
        await f.PostAndWaitAsync(fam.Amanda, paThread, "hi");
        var events = await f.ThreadEventsAsync(paThread);
        events.OfType<TurnCompleted>().ShouldNotBeEmpty();

        var key = await CreateApiKeyAsync(fam.Amanda);
        f.Model.Script(new FakeStep("v1 allowed in alert-only mode"));
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {key}");
            s.Post.Json(new
            {
                model = "jules",
                messages = new[] { new { role = "user", content = "hello" } },
            }).ToUrl("/v1/chat/completions");
            s.StatusCodeShouldBe(HttpStatusCode.OK);
        });
    }

    [Fact]
    public async Task enforcer_precedence_is_org_daily_then_org_monthly_then_person_monthly_and_chain_failover_selects_free_entry()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var (_, paThread) = await AmandaPrivateAsync(fam);
        var enforcer = f.Host.Services.GetRequiredService<ISpendCapEnforcer>();
        var now = f.Clock.GetUtcNow();

        // Seed $10 today for Amanda (fake/m at $10/1M in) -> exceeds daily ($5), monthly ($8), person ($6)
        await SeedCallAsync(orgId, paThread, fam.Amanda, "fake", "m", inputTokens: 1_000_000, at: now);
        await PutGovernanceAsync(fam.Jeff, dailyOrgCapUsd: 5m, monthlyOrgCapUsd: 8m, monthlyPerPersonCapUsd: 6m, enforceHardCaps: true);

        // 1. All 3 exceeded -> OrgDaily wins
        var vDaily = await enforcer.CheckAsync(orgId, fam.Amanda, "fake", "m");
        vDaily.Blocked.ShouldBeTrue();
        vDaily.Scope.ShouldBe(SpendCapScope.OrgDaily);
        vDaily.UserMessage!.ShouldNotContain("$");
        vDaily.ApiMessage!.ShouldNotContain("$");

        // 2. Daily raised above spend -> OrgMonthly wins over PersonMonthly
        await PutGovernanceAsync(fam.Jeff, dailyOrgCapUsd: 50m, monthlyOrgCapUsd: 8m, monthlyPerPersonCapUsd: 6m, enforceHardCaps: true);
        var vMonthly = await enforcer.CheckAsync(orgId, fam.Amanda, "fake", "m");
        vMonthly.Blocked.ShouldBeTrue();
        vMonthly.Scope.ShouldBe(SpendCapScope.OrgMonthly);
        vMonthly.UserMessage!.ShouldNotContain("$");

        // 3. Monthly raised above spend -> PersonMonthly wins
        await PutGovernanceAsync(fam.Jeff, dailyOrgCapUsd: 50m, monthlyOrgCapUsd: 50m, monthlyPerPersonCapUsd: 6m, enforceHardCaps: true);
        var vPerson = await enforcer.CheckAsync(orgId, fam.Amanda, "fake", "m");
        vPerson.Blocked.ShouldBeTrue();
        vPerson.Scope.ShouldBe(SpendCapScope.PersonMonthly);
        vPerson.UserMessage!.ShouldNotContain("$");

        // 4. Chain failover: paid primary + paid backup + $0 free backup -> selects freeIdx (2)
        var mixedChain = new List<(string Provider, string Model)>
        {
            ("fake", "m"),
            ("fake", "m-backup"),
            ("echo", "echo-free"),
        };
        var (freeIdx, mixedVerdict) = await enforcer.FindFirstAllowedChainEntryAsync(orgId, fam.Amanda, mixedChain);
        freeIdx.ShouldBe(2);
        mixedVerdict.Allowed.ShouldBeTrue();

        // 5. Chain failover: all paid -> returns (null, blocked)
        var allPaidChain = new List<(string Provider, string Model)>
        {
            ("fake", "m"),
            ("fake", "m-backup"),
        };
        var (blockedIdx, blockedVerdict) = await enforcer.FindFirstAllowedChainEntryAsync(orgId, fam.Amanda, allPaidChain);
        blockedIdx.ShouldBeNull();
        blockedVerdict.Blocked.ShouldBeTrue();
        blockedVerdict.Scope.ShouldBe(SpendCapScope.PersonMonthly);
    }

    [Fact]
    public async Task person_monthly_cap_blocks_member_a_allows_member_b_fails_over_to_free_and_never_poisons_skips()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var (paRoom, paThread) = await AmandaPrivateAsync(fam);
        await SeedCallAsync(orgId, paThread, fam.Amanda, "fake", "m", inputTokens: 1_000_000); // $10
        await PutGovernanceAsync(fam.Jeff, monthlyPerPersonCapUsd: 5m, enforceHardCaps: true);

        // 1. Amanda's paid turn fails cleanly with spend_cap:person_monthly:, zero $, zero ProviderSkips
        await f.PostAndWaitAsync(fam.Amanda, paThread, "blocked request");
        var amandaEvents = await f.ThreadEventsAsync(paThread);
        var failed = amandaEvents.OfType<TurnFailed>().ShouldHaveSingleItem();
        failed.Reason.ShouldStartWith("spend_cap:person_monthly:");
        failed.Reason.ShouldNotContain("$");
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", "m").ShouldBeNull();

        await using (var q = f.Query())
        {
            var turnRec = await q.LoadAsync<TurnRecord>(failed.TurnId);
            turnRec.ShouldNotBeNull();
            turnRec.FailureReason.ShouldBe(failed.Reason);
        }

        // 2. Jeff (Member B) still succeeds on the exact same paid model
        f.Model.Script(new FakeStep("member b ok"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "allowed request");
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnCompleted>().ShouldNotBeEmpty();

        // 3. Paid primary + paid backup + $0 free backup switches directly to free backup (FallbackReason.SpendCap)
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await s.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Provider = "fake";
            agent.Model = "m";
            agent.Fallbacks = [new ProviderChoice("fake", "m-backup"), new ProviderChoice("echo", "echo-free")];
            s.Store(agent);
            await s.SaveChangesAsync();
        }
        await PutGovernanceAsync(
            fam.Jeff,
            monthlyPerPersonCapUsd: 5m,
            enforceHardCaps: true,
            overrides:
            [
                new { provider = "fake", model = "m", inputPerMillionUsd = 10.0m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
                new { provider = "fake", model = "m-backup", inputPerMillionUsd = 10.0m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
            ]);

        await f.PostAndWaitAsync(fam.Amanda, paThread, "should use free backup");
        var failoverEvents = await f.ThreadEventsAsync(paThread);
        var switched = failoverEvents.OfType<TurnProviderSwitched>().ShouldHaveSingleItem();
        switched.Entry.ShouldBe(2);
        switched.Reason.ShouldBe(FallbackReason.SpendCap);
        failoverEvents.OfType<TurnCompleted>().ShouldHaveSingleItem();

        // 4. $0 free primary throwing a provider error does NOT fail over to a paid backup while capped
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await s.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Provider = "fake";
            agent.Model = "free-primary";
            agent.Fallbacks = [new ProviderChoice("fake", "m")];
            s.Store(agent);
            await s.SaveChangesAsync();
        }
        await PutGovernanceAsync(
            fam.Jeff,
            monthlyPerPersonCapUsd: 5m,
            enforceHardCaps: true,
            overrides:
            [
                new { provider = "fake", model = "free-primary", inputPerMillionUsd = 0m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
                new { provider = "fake", model = "m", inputPerMillionUsd = 10.0m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
            ]);

        var thread2 = await f.StartThreadAsync(fam.Amanda, paRoom);
        f.Model.Script(new FakeStep(Throw: new ProviderException("free model down", ErrorDecision.Fail, null, usageLimit: true)));
        var beforeCalls = f.Model.Calls.Count;
        await f.PostAndWaitAsync(fam.Amanda, thread2, "free primary fails");
        var freeFailEvents = await f.ThreadEventsAsync(thread2);
        freeFailEvents.OfType<TurnProviderSwitched>().ShouldBeEmpty();
        freeFailEvents.OfType<TurnFailed>().ShouldHaveSingleItem();
        // Should only have called free-primary once, never failing over to paid "m"
        f.Model.Calls.Count.ShouldBe(beforeCalls + 1);
    }

    [Fact]
    public async Task v1_endpoints_and_voice_return_429_without_orphan_threads_and_preserve_404_precedence()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var (_, paThread) = await AmandaPrivateAsync(fam);
        await SeedCallAsync(orgId, paThread, fam.Amanda, "fake", "m", inputTokens: 1_000_000); // $10
        await PutGovernanceAsync(fam.Jeff, monthlyPerPersonCapUsd: 5m, enforceHardCaps: true);

        var amandaKey = await CreateApiKeyAsync(fam.Amanda);

        int threadsBefore;
        await using (var q = f.Query())
            threadsBefore = await q.Query<ConversationThread>().Where(t => t.OrgId == orgId).CountAsync();

        // /v1/chat/completions pre-flight -> 429 insufficient_quota / spend_cap_exceeded
        var ccRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {amandaKey}");
            s.Post.Json(new
            {
                model = "jules",
                messages = new[] { new { role = "user", content = "hi" } },
            }).ToUrl("/v1/chat/completions");
            s.StatusCodeShouldBe(HttpStatusCode.TooManyRequests);
        });
        var ccBody = await ccRes.ReadAsTextAsync();
        ccBody.ShouldContain("insufficient_quota");
        ccBody.ShouldContain("spend_cap_exceeded");
        ccBody.ShouldNotContain("$");

        // /v1/responses invalid previous_response_id still returns 404 (not 429)
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {amandaKey}");
            s.Post.Json(new
            {
                model = "jules",
                input = "hi",
                previous_response_id = "resp_00000000000000000000000000000000",
            }).ToUrl("/v1/responses");
            s.StatusCodeShouldBe(HttpStatusCode.NotFound);
        });

        // /v1/responses pre-flight -> 429
        var respRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {amandaKey}");
            s.Post.Json(new
            {
                model = "jules",
                input = "hi",
            }).ToUrl("/v1/responses");
            s.StatusCodeShouldBe(HttpStatusCode.TooManyRequests);
        });
        (await respRes.ReadAsTextAsync()).ShouldContain("spend_cap_exceeded");

        // No orphan threads created by blocked /v1/* requests
        await using (var q = f.Query())
            (await q.Query<ConversationThread>().Where(t => t.OrgId == orgId).CountAsync()).ShouldBe(threadsBefore);

        // Configure remote paid voice TTS endpoint (non-local URL)
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new VoiceSettings
            {
                Id = VoiceSettings.IdFor(orgId),
                OrgId = orgId,
                TtsEnabled = true,
                TtsKind = VoiceProviderKinds.OpenAiCustom,
                TtsBaseUrl = "https://voice.example.invalid/v1",
                TtsModel = "tts-1",
                TtsVoice = "alloy",
                SttEnabled = true,
                SttKind = VoiceProviderKinds.OpenAiCustom,
                SttBaseUrl = "https://voice.example.invalid/v1",
                SttModel = "whisper-1",
                MaxAudioBytes = 1024 * 1024,
            });
            await s.SaveChangesAsync();
        }

        // /v1/audio/speech -> 429 insufficient_quota / spend_cap_exceeded
        var speechRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {amandaKey}");
            s.Post.Json(new { model = "tts-1", input = "hello world" }).ToUrl("/v1/audio/speech");
            s.StatusCodeShouldBe(HttpStatusCode.TooManyRequests);
        });
        (await speechRes.ReadAsTextAsync()).ShouldContain("spend_cap_exceeded");

        // /api/voice/speak -> 429
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { text = "hello world" }).ToUrl("/api/voice/speak");
            s.StatusCodeShouldBe(HttpStatusCode.TooManyRequests);
        });
    }

    [Fact]
    public async Task v1_chat_completions_mid_flight_spend_cap_failure_returns_429()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["board_list"]);
        await PutGovernanceAsync(fam.Jeff, monthlyPerPersonCapUsd: 5m, enforceHardCaps: true);

        var key = await CreateApiKeyAsync(fam.Amanda);

        // Step 1 is under cap, emits a tool call with 600,000 input tokens ($6 > $5 cap).
        // Step 2 hits CheckAsync and fails mid-turn with spend_cap:person_monthly:.
        f.Model.Script(
            new FakeStep(
                Calls: [new("c1", "board_list", "{}")],
                InputTokens: 600_000,
                OutputTokens: 0));

        var res = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {key}");
            s.Post.Json(new
            {
                model = "jules",
                messages = new[] { new { role = "user", content = "trigger mid-flight cap" } },
            }).ToUrl("/v1/chat/completions");
            s.StatusCodeShouldBe(HttpStatusCode.TooManyRequests);
        });
        var body = await res.ReadAsTextAsync();
        body.ShouldContain("insufficient_quota");
        body.ShouldContain("spend_cap_exceeded");
        body.ShouldNotContain("$");
    }

    [Fact]
    public async Task org_cap_blocks_scheduled_jobs_and_kanban_cards_cleanly_without_stranding_saga()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["board_list", "card_comment", "card_move"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        await SeedCallAsync(orgId, fam.PJThread, fam.Jeff, "fake", "m", inputTokens: 2_000_000); // $20
        await PutGovernanceAsync(fam.Jeff, dailyOrgCapUsd: 5m, enforceHardCaps: true);

        // 1. Scheduled job blocked at start -> OverBudget, zero JobOutage, zero model call
        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Owner = fam.Jeff,
            Agent = "jules",
            Name = "Blocked morning brief",
            Instruction = "Check status.",
            Schedule = new JobSchedule("0 8 * * 1", null),
            TimeZone = "America/New_York",
            NextRunAt = f.Clock.GetUtcNow().AddMinutes(-1),
            State = JobState.On,
        };
        await f.InsertJobsAsync(job);

        var callsBefore = f.Model.Calls.Count;
        await f.TickJobsAsync(f.Clock.GetUtcNow());
        f.Model.Calls.Count.ShouldBe(callsBefore);

        await using (var q = f.Query())
        {
            var storedJob = (await q.LoadAsync<Job>(job.Id)).ShouldNotBeNull();
            storedJob.FaultStreak.ShouldBe(0);
            storedJob.Last.ShouldNotBeNull();
            storedJob.Last.Outcome.ShouldBe(JobOutcomes.OverBudget);
            (await q.Query<JobOutage>().Where(o => o.Owner == fam.Jeff).ToListAsync()).ShouldBeEmpty();
        }

        // 2. Idle Kanban card dispatch blocked -> Failed, stays in Ready (never moves to InProgress)
        var boardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Cap Board" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var board = JsonSerializer.Deserialize<BoardCreatedResponse>(await boardRes.ReadAsTextAsync(), WebJson)!.Board;

        WorkCardView? idleCard = null;
        await TrackAsync(async _ =>
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Json(new
                {
                    title = "Blocked card",
                    description = "Should fail cleanly",
                    column = CardColumn.Ready,
                    assigneeId = "jules",
                    assigneeKind = AssigneeKind.Agent,
                }).ToUrl($"/api/boards/{board.Id}/cards");
                s.StatusCodeShouldBe(201);
            });
            idleCard = JsonSerializer.Deserialize<CardCreatedResponse>(await res.ReadAsTextAsync(), WebJson)!.Card;
        });

        await using (var q = f.Query())
        {
            var stored = (await q.LoadAsync<WorkCard>(idleCard!.Id)).ShouldNotBeNull();
            stored.Column.ShouldBe(CardColumn.Ready);
            stored.DispatchStatus.ShouldBe(CardDispatchStatus.Failed);
            stored.LastDispatchSummary.ShouldNotBeNull();
            stored.LastDispatchSummary.ShouldNotContain("$");
        }
    }

    [Fact]
    public async Task check_org_spend_alert_uses_enforced_key_and_rollup_preserves_background_person_id()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var now = f.Clock.GetUtcNow();

        await TrackAsync(_ => PutGovernanceAsync(fam.Jeff, dailyOrgCapUsd: 5m, enforceHardCaps: true));
        await SeedCallAsync(orgId, fam.PJThread, fam.Jeff, "fake", "m", inputTokens: 1_000_000, at: now); // $10

        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .SendMessageAndWaitAsync(new CheckOrgSpendAlert(orgId));
        var alert = tracked.Sent.MessagesOf<SendAdminOperationalAlert>().ShouldHaveSingleItem();
        alert.Kind.ShouldContain(":exceeded:enforced:");
        alert.Subject.ShouldContain("Hard spend cap reached");
        alert.Body.ShouldContain("Hard cap enforcement is active");

        // BackgroundProviderCallRecord older than 90 days keeps PersonId through RollupProviderCallsHandler
        var oldAt = now.AddDays(-120);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new BackgroundProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                ThreadId = fam.PJThread,
                PersonId = fam.Amanda,
                Agent = "jules",
                Purpose = "subagent",
                Provider = "fake",
                Model = "m",
                InputTokens = 100_000,
                OutputTokens = 20_000,
                CachedInputTokens = 0,
                At = oldAt,
            });
            await s.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .SendMessageAndWaitAsync(new RollupProviderCalls(now));

        await using (var q = f.Query())
        {
            var rollup = (await q.Query<ProviderCallDailyRollup>()
                .Where(r => r.OrgId == orgId && r.PersonId == fam.Amanda)
                .ToListAsync()).ShouldHaveSingleItem();
            rollup.InputTokens.ShouldBe(100_000);
            rollup.OutputTokens.ShouldBe(20_000);
        }
    }

    [Fact]
    public async Task delegate_task_blocks_new_and_resume_when_capped_and_subagent_persists_attributed_pending_step_record()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["board_list", DelegateTaskTool.Name]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var (paRoom, paThread) = await AmandaPrivateAsync(fam);
        var now = f.Clock.GetUtcNow();

        // 1. Under cap: run a real subagent step that emits a tool call (SavePendingStepAsync path)
        var runId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new SubagentRun
            {
                Id = runId,
                OrgId = orgId,
                RoomId = paRoom,
                ParentThreadId = paThread,
                ParentTurnId = Guid.NewGuid(),
                ParentAgentId = "jules",
                SpeakerId = fam.Amanda,
                Audience = [fam.Amanda],
                TargetAgentId = "jules",
                AllowedTools = ["board_list"],
                TaskPrompt = "List boards and summarize",
                Status = SubagentStatus.Running,
                MaxSteps = 4,
                Step = 0,
                LeaseId = leaseId,
                StartedAt = now,
                CreatedAt = now,
            });
            await s.SaveChangesAsync();
        }

        f.Model.Script(
            new FakeStep(Calls: [new("c1", "board_list", "{}")], InputTokens: 120_000, OutputTokens: 5_000),
            new FakeStep("Subagent complete.", InputTokens: 10_000, OutputTokens: 1_000));

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .SendMessageAndWaitAsync(new RunSubagentStep(runId, 1, Attempt: 0, LeaseId: leaseId));

        await using (var q = f.Query())
        {
            var expectedId = RunSubagentStepHandler.SubagentCallRecordId(runId, 1);
            var bgRec = (await q.LoadAsync<BackgroundProviderCallRecord>(expectedId)).ShouldNotBeNull();
            bgRec.OrgId.ShouldBe(orgId);
            bgRec.PersonId.ShouldBe(fam.Amanda);
            bgRec.Purpose.ShouldBe("subagent");
            bgRec.InputTokens.ShouldBe(120_000);
            bgRec.OutputTokens.ShouldBe(5_000);
        }

        // 2. Exceed Amanda's personal cap with EnforceHardCaps = true
        var pausedRunId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new SubagentRun
            {
                Id = pausedRunId,
                OrgId = orgId,
                RoomId = paRoom,
                ParentThreadId = paThread,
                ParentTurnId = Guid.NewGuid(),
                ParentAgentId = "jules",
                SpeakerId = fam.Amanda,
                Audience = [fam.Amanda],
                TargetAgentId = "jules",
                AllowedTools = ["board_list"],
                TaskPrompt = "Paused run to resume",
                Status = SubagentStatus.Paused,
                MaxSteps = 4,
                Step = 1,
                CreatedAt = now,
            });
            await s.SaveChangesAsync();
        }

        await SeedCallAsync(orgId, paThread, fam.Amanda, "fake", "m", inputTokens: 1_000_000, at: now); // $10
        await TrackAsync(_ => PutGovernanceAsync(fam.Jeff, monthlyPerPersonCapUsd: 5m, enforceHardCaps: true));

        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(paRoom),
            new ThreadId(paThread),
            new PersonId(fam.Amanda),
            new HashSet<PersonId> { new(fam.Amanda) },
            new AgentId("jules"),
            null,
            [Initiators.Person(new PersonId(fam.Amanda))],
            new TurnId(Guid.NewGuid()));

        await using var scope = f.Host.Services.CreateAsyncScope();
        var tool = new DelegateTaskTool();

        // New run branch blocked
        var newResult = await tool.InvokeAsync(
            new ToolCall("d1", DelegateTaskTool.Name, """{"task":"new delegated task"}"""),
            ctx,
            scope.ServiceProvider,
            CancellationToken.None);
        newResult.Outcome.ShouldBe(ToolOutcome.Failed);
        newResult.Content.ShouldNotContain("$");
        newResult.Content.ShouldContain("spend cap");

        // Resume run branch blocked
        var resumeResult = await tool.InvokeAsync(
            new ToolCall("d2", DelegateTaskTool.Name, $$"""{"resume_run_id":"{{pausedRunId:D}}"}"""),
            ctx,
            scope.ServiceProvider,
            CancellationToken.None);
        resumeResult.Outcome.ShouldBe(ToolOutcome.Failed);
        resumeResult.Content.ShouldNotContain("$");
        resumeResult.Content.ShouldContain("spend cap");

        await using (var q = f.Query())
        {
            (await q.LoadAsync<SubagentRun>(pausedRunId))!.Status.ShouldBe(SubagentStatus.Paused);
            (await q.Query<SubagentRun>().Where(r => r.OrgId == orgId).CountAsync()).ShouldBe(2);
        }
    }

    [Fact]
    public async Task ask_advisor_is_blocked_and_memory_learner_stops_gracefully_preserving_cursor()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [AskAdvisorTool.Name, "memory_search"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var now = f.Clock.GetUtcNow();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await s.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.EscalationModel = new ProviderChoice("fake", "advisor-paid");
            agent.MemoryLearningOff = false;
            s.Store(agent);
            await s.SaveChangesAsync();
        }

        // Run a normal turn first while uncapped so LearnFromChat has a thread & turn cursor
        f.Model.Script(new FakeStep("Hello!"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "remember I prefer concise replies");
        var turnId = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().Single().TurnId;
        var memQuiet = f.Host.Services.GetRequiredService<MemoryLearningSettings>().Quiet;
        f.Clock.Advance(memQuiet + TimeSpan.FromMinutes(1));

        // Seed spend & enable org hard cap
        await SeedCallAsync(orgId, fam.PJThread, fam.Jeff, "fake", "m", inputTokens: 1_000_000, at: f.Clock.GetUtcNow()); // $10
        await TrackAsync(_ => PutGovernanceAsync(
            fam.Jeff,
            dailyOrgCapUsd: 5m,
            enforceHardCaps: true,
            overrides:
            [
                new { provider = "fake", model = "m", inputPerMillionUsd = 10m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
                new { provider = "fake", model = "advisor-paid", inputPerMillionUsd = 10m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
            ]));

        var callsBefore = f.Model.Calls.Count;

        // 1. ask_advisor blocked cleanly with zero LLM calls and zero $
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
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var advisorRes = await new AskAdvisorTool().InvokeAsync(
                new ToolCall("adv1", AskAdvisorTool.Name, """{"question":"architecture check"}"""),
                ctx,
                scope.ServiceProvider,
                CancellationToken.None);
            advisorRes.Outcome.ShouldBe(ToolOutcome.Failed);
            advisorRes.Content.ShouldNotContain("$");
            advisorRes.Content.ShouldContain("spend cap");
        }

        // 2. MemoryLearner stops gracefully preserving cursor (UpToVersion == 0)
        await f.Host.InvokeMessageAndWaitAsync(new LearnFromChat(fam.PJThread, turnId));
        f.Model.Calls.Count.ShouldBe(callsBefore);

        await using (var q = f.Query())
        {
            var ml = (await q.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(fam.PJThread, "jules"))).ShouldNotBeNull();
            ml.Outcome.ShouldBe(MemoryLearning.Stopped);
            ml.UpToVersion.ShouldBe(0);
        }
    }

    [Fact]
    public async Task blocked_card_comment_preserves_active_turn_and_mid_run_job_cap_failure_ends_over_budget()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["board_list", "card_comment", "card_move"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var now = f.Clock.GetUtcNow();

        await SeedCallAsync(orgId, fam.PJThread, fam.Jeff, "fake", "m", inputTokens: 1_000_000, at: now); // $10
        await TrackAsync(_ => PutGovernanceAsync(fam.Jeff, dailyOrgCapUsd: 5m, enforceHardCaps: true));

        // 1. Blocked CardCommentAdded on a card with an active running turn preserves ActiveTurnId & saga
        var boardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Active Saga Board" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var board = JsonSerializer.Deserialize<BoardCreatedResponse>(await boardRes.ReadAsTextAsync(), WebJson)!.Board;

        var activeTurnId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new WorkCard
            {
                Id = cardId,
                BoardId = board.Id,
                OrgId = orgId,
                Title = "Running card",
                Description = "In progress",
                Column = CardColumn.InProgress,
                Assignee = new CardAssignee(AssigneeKind.Agent, "jules", "Jules"),
                DispatchStatus = CardDispatchStatus.Running,
                ActiveDispatchTurnId = activeTurnId,
                CreatedById = fam.Jeff.ToString("D"),
                CreatedAt = now,
                UpdatedAt = now,
            });
            s.Insert(new CardWorkflowSaga
            {
                Id = cardId,
                BoardId = board.Id,
                TriggerPersonId = fam.Jeff,
                ActiveTurnId = activeTurnId,
                StartedAt = now,
            });
            await s.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .SendMessageAndWaitAsync(new CardCommentAdded(cardId, board.Id, fam.Jeff, "Jeff", Guid.NewGuid(), "blocked follow-up"));

        await using (var q = f.Query())
        {
            var card = (await q.LoadAsync<WorkCard>(cardId)).ShouldNotBeNull();
            card.DispatchStatus.ShouldBe(CardDispatchStatus.Running);
            card.ActiveDispatchTurnId.ShouldBe(activeTurnId);
            card.LastDispatchSummary.ShouldNotBeNull();
            card.LastDispatchSummary.ShouldContain("spend cap");
            card.LastDispatchSummary.ShouldNotContain("$");

            var saga = (await q.LoadAsync<CardWorkflowSaga>(cardId)).ShouldNotBeNull();
            saga.ActiveTurnId.ShouldBe(activeTurnId);
        }

        // 2. Mid-run scheduled job cap failure closes OverBudget with zero FaultStreak / zero JobOutage
        var jobRunId = Guid.NewGuid();
        var jobTurnId = Guid.NewGuid();
        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Owner = fam.Jeff,
            Agent = "jules",
            Name = "Mid-run cap job",
            Instruction = "Check status.",
            Schedule = new JobSchedule("0 8 * * 1", null),
            TimeZone = "America/New_York",
            NextRunAt = now.AddDays(1),
            State = JobState.On,
            Run = new JobRun(jobRunId, now, now, jobTurnId, null, now, fam.PJThread),
        };
        var failedTurn = new TurnRecord
        {
            Id = jobTurnId,
            ThreadId = fam.PJThread,
            Speaker = fam.Jeff,
            Agent = "jules",
            Status = TurnStatus.Failed,
            FailureReason = SpendCapMessages.FailureReasonFor(SpendCapScope.OrgDaily),
        };

        Organization org;
        Person owner;
        AgentDefinition agent;
        Room room;
        await using (var q = f.Query())
        {
            org = (await q.LoadAsync<Organization>(orgId))!;
            owner = (await q.LoadAsync<Person>(fam.Jeff))!;
            agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
            room = (await q.LoadAsync<Room>(fam.PJ))!;
        }
        var scene = new JobScene(org, owner, agent, room, null, null);
        var (ops, _) = JobRuns.End(job, JobEndings.Failed, failedTurn, null, scene, now);

        job.FaultStreak.ShouldBe(0);
        job.Last.ShouldNotBeNull();
        job.Last.Outcome.ShouldBe(JobOutcomes.OverBudget);
        job.Last.Error.ShouldNotBeNull();
        job.Last.Error.ShouldNotContain("$");
        ops.OfType<IStorageAction<JobOutage>>().ShouldBeEmpty();
        ops.OfType<Insert<JobOutage>>().ShouldBeEmpty();
        ops.OfType<Store<JobOutage>>().ShouldBeEmpty();
    }
}
