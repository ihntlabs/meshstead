using JasperFx.Events;
using Meshstead.Advisors;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Voice;

namespace Meshstead.Core.Tests.Orgs;

public class SpendCapGateTests
{
    [Fact]
    public void cost_governance_defaults_to_alert_only()
    {
        var config = new CostGovernanceConfig { OrgId = Guid.NewGuid(), DailyOrgCapUsd = 10m };
        config.EnforceHardCaps.ShouldBeFalse();
        config.HasAnyCap.ShouldBeTrue();
        config.IsHardCapActive.ShouldBeFalse();

        config.EnforceHardCaps = true;
        config.IsHardCapActive.ShouldBeTrue();

        var uncapped = new CostGovernanceConfig { OrgId = Guid.NewGuid(), EnforceHardCaps = true };
        uncapped.HasAnyCap.ShouldBeFalse();
        uncapped.IsHardCapActive.ShouldBeFalse();
    }

    [Theory]
    [InlineData("ollama", "llama-3.3-70b", null, null)]
    [InlineData("lmstudio", "gpt-4o", null, null)]
    [InlineData("echo", "echo", null, null)]
    [InlineData("chatgpt-account", "gpt-5", null, null)]
    [InlineData("chatgpt", "gpt-4o", null, null)]
    [InlineData("browser", "default", null, null)]
    [InlineData("edge", "en-US-AriaNeural", null, null)]
    [InlineData("my-sub", "gpt-5", "chatgpt-account", null)]
    [InlineData("my-local", "llama-3.3-70b", "openai-compatible", "http://127.0.0.1:11434/v1")]
    [InlineData("my-local", "llama-3.3-70b", "openai-custom", "http://localhost:8000/v1")]
    [InlineData("my-local", "llama-3.3-70b", "provider", "http://[::1]:1234/v1")]
    [InlineData("my-jev", "jev-small", "jev", "http://host.docker.internal:11434")]
    [InlineData("my-gem", "gemini-2.5-flash", "gemini-provider", "http://host.containers.internal:8080")]
    [InlineData("lan-vllm", "claude-sonnet-4", "openai-compatible", "http://192.168.1.50:8000/v1")]
    [InlineData("lan-ten", "gpt-4o", "openai-compatible", "http://10.0.0.5:8000/v1")]
    [InlineData("lan-172", "gpt-4o", "openai-compatible", "http://172.16.4.2:8000/v1")]
    public void free_calls_and_local_urls_always_resolve_free(
        string provider,
        string model,
        string? providerKind,
        string? providerBaseUrl)
    {
        ModelPricingCatalog.IsFreeCall(provider, model, null, providerKind, providerBaseUrl).ShouldBeTrue();
        var (rate, source) = ModelPricingCatalog.Resolve(provider, model, null, providerKind, providerBaseUrl);
        source.ShouldBe("free");
        rate.ShouldBe(ModelPricingCatalog.Zero);
    }

    [Fact]
    public void overrides_win_over_free_and_catalog_and_unpriced_remote_is_not_free()
    {
        var zeroOverride = new ModelPriceOverride("anthropic", "claude-opus-4", 0m, 0m, 0m);
        ModelPricingCatalog.IsFreeCall("anthropic", "claude-opus-4", [zeroOverride], "anthropic", "https://api.anthropic.com")
            .ShouldBeTrue();
        var (zeroRate, zeroSource) = ModelPricingCatalog.Resolve("anthropic", "claude-opus-4", [zeroOverride], "anthropic", "https://api.anthropic.com");
        zeroSource.ShouldBe("override");
        zeroRate.ShouldBe(ModelPricingCatalog.Zero);

        var paidFakeOverride = new ModelPriceOverride("fake", "m", 10m, 0m, 10m);
        ModelPricingCatalog.IsFreeCall("fake", "m", [paidFakeOverride]).ShouldBeFalse();
        var (paidRate, paidSource) = ModelPricingCatalog.Resolve("fake", "m", [paidFakeOverride]);
        paidSource.ShouldBe("override");
        paidRate!.InputPerMillionUsd.ShouldBe(10m);

        ModelPricingCatalog.IsFreeCall("custom-cloud", "unlisted-model-x", null, "openai-compatible", "https://api.example.com/v1")
            .ShouldBeFalse();
        var (unpricedRate, unpricedSource) = ModelPricingCatalog.Resolve("custom-cloud", "unlisted-model-x", null, "openai-compatible", "https://api.example.com/v1");
        unpricedSource.ShouldBe("unpriced");
        unpricedRate.ShouldBeNull();

        // Arbitrary container hostname without literal IP/local kind is rejected by LocalProviderUrlPolicy.
        ModelPricingCatalog.IsFreeCall("my-vllm", "unlisted-local-model", null, "openai-compatible", "http://vllm:8000/v1")
            .ShouldBeFalse();
    }

    [Fact]
    public void per_row_provider_hint_isolation_never_undercounts_paid_history()
    {
        var hints = new Dictionary<string, ProviderPricingHint>(StringComparer.OrdinalIgnoreCase)
        {
            ["anthropic"] = new("anthropic", "https://api.anthropic.com"),
            ["local-echo"] = new("echo", "http://127.0.0.1:11434/v1"),
        };

        // Historical paid row priced with its own hint stays paid even when the candidate call is local-echo.
        var (histRate, histSource) = ModelPricingCatalog.Resolve(
            "anthropic", "claude-sonnet-4-20250514", null,
            hints["anthropic"].Kind, hints["anthropic"].BaseUrl);
        histSource.ShouldBe("catalog");
        ModelPricingCatalog.EstimateUsd(1_000_000, 0, 0, histRate).ShouldBe(3.00m);

        var (candRate, candSource) = ModelPricingCatalog.Resolve(
            "local-echo", "claude-sonnet-4-20250514", null,
            hints["local-echo"].Kind, hints["local-echo"].BaseUrl);
        candSource.ShouldBe("free");
        ModelPricingCatalog.EstimateUsd(1_000_000, 0, 0, candRate).ShouldBe(0m);
    }

    [Fact]
    public void round_usd_unifies_cap_evaluation_at_boundary()
    {
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var personId = Guid.NewGuid();
        var config = new CostGovernanceConfig
        {
            OrgId = Guid.NewGuid(),
            DailyOrgCapUsd = 10m,
            MonthlyOrgCapUsd = 10m,
            MonthlyPerPersonCapUsd = 10m,
            AlertThresholdPercent = 80,
            EnforceHardCaps = true,
        };

        ModelPricingCatalog.RoundUsd(9.99996m).ShouldBe(10.0000m);
        ModelPricingCatalog.RoundUsd(9.99994m).ShouldBe(9.9999m);

        var exceeded = ModelPricingCatalog.EvaluateCaps(
            config,
            todayOrgUsd: 9.99996m,
            monthOrgUsd: 9.99996m,
            new Dictionary<Guid, decimal> { [personId] = 9.99996m },
            now);
        exceeded.Count.ShouldBe(3);
        exceeded.ShouldAllBe(e => e.Tier == "exceeded" && e.CurrentUsd == 10.0000m && e.PercentUsed == 100m);

        var below = ModelPricingCatalog.EvaluateCaps(
            config,
            todayOrgUsd: 9.99994m,
            monthOrgUsd: 9.99994m,
            new Dictionary<Guid, decimal> { [personId] = 9.99994m },
            now);
        below.Count.ShouldBe(3);
        below.ShouldAllBe(e => e.Tier == "threshold" && e.CurrentUsd == 9.9999m);
    }

    [Fact]
    public async Task chain_selection_contract_handles_empty_skipped_and_no_enforcer()
    {
        var orgId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var noCap = NoSpendCapEnforcer.Instance;

        var empty = await noCap.FindFirstAllowedChainEntryAsync(orgId, personId, []);
        empty.AllowedEntry.ShouldBeNull();
        empty.PrimaryVerdict.Allowed.ShouldBeTrue();

        var chain = new List<(string Provider, string Model)>
        {
            ("anthropic", "claude-sonnet-4"),
            ("openai", "gpt-4o"),
            ("ollama", "llama3"),
        };

        var oob = await noCap.FindFirstAllowedChainEntryAsync(orgId, personId, chain, startIndex: 3);
        oob.AllowedEntry.ShouldBeNull();
        oob.PrimaryVerdict.Allowed.ShouldBeTrue();

        var neg = await noCap.FindFirstAllowedChainEntryAsync(orgId, personId, chain, startIndex: -1);
        neg.AllowedEntry.ShouldBeNull();
        neg.PrimaryVerdict.Allowed.ShouldBeTrue();

        var firstAvailable = await noCap.FindFirstAllowedChainEntryAsync(
            orgId, personId, chain, startIndex: 0,
            isSkipped: (p, _) => p == "anthropic");
        firstAvailable.AllowedEntry.ShouldBe(1);
        firstAvailable.PrimaryVerdict.Allowed.ShouldBeTrue();

        var allSkipped = await noCap.FindFirstAllowedChainEntryAsync(
            orgId, personId, chain, startIndex: 1,
            isSkipped: (_, _) => true);
        allSkipped.AllowedEntry.ShouldBe(1);
        allSkipped.PrimaryVerdict.Allowed.ShouldBeTrue();

        noCap.ShouldPublishSpendAlert(orgId).ShouldBeFalse();
        (await noCap.CheckOrgHardCapStatusAsync(orgId)).Blocked.ShouldBeFalse();
    }

    [Fact]
    public void spend_cap_messages_never_leak_dollar_figures_and_round_trip_prefix()
    {
        foreach (var scope in Enum.GetValues<SpendCapScope>())
        {
            var verdict = SpendCapMessages.VerdictFor(scope);
            verdict.Blocked.ShouldBeTrue();
            verdict.Scope.ShouldBe(scope);
            verdict.UserMessage!.ShouldNotContain("$");
            verdict.ApiMessage!.ShouldNotContain("$");
            verdict.FailureReason!.ShouldNotContain("$");
            SpendCapMessages.IsSpendCapReason(verdict.FailureReason).ShouldBeTrue();
            SpendCapMessages.StripPrefix(verdict.FailureReason!).ShouldBe(verdict.UserMessage);
        }

        SpendCapMessages.OrgDailyMemberBanner.ShouldNotContain("$");
        SpendCapMessages.OrgMonthlyMemberBanner.ShouldNotContain("$");
        SpendCapMessages.IsSpendCapReason("timeout: provider down").ShouldBeFalse();
        SpendCapMessages.StripPrefix("timeout: provider down").ShouldBe("timeout: provider down");
    }

    [Fact]
    public void turn_record_projection_captures_failure_reason_and_keeps_escalated_sticky()
    {
        var proj = new TurnRecordProjection();
        var turnId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        IEvent Wrap(object data) => new Event<object>(data) { StreamId = threadId };

        var snap = proj.Evolve(null, turnId, Wrap(new TurnStarted(
            turnId, Guid.NewGuid(), "ada", Guid.NewGuid(), TurnMode.Required, now, NamedPlainly: false, Escalated: true)));
        snap.Escalated.ShouldBeTrue();

        snap = proj.Evolve(snap, turnId, Wrap(new TurnProviderSwitched(
            turnId, 2, 1, "anthropic", "claude-opus-4", FallbackReason.NotAnswering, now, Escalated: false)));
        snap.Escalated.ShouldBeTrue();

        var reason = SpendCapMessages.FailureReasonFor(SpendCapScope.OrgDaily);
        snap = proj.Evolve(snap, turnId, Wrap(new TurnFailed(turnId, reason)));
        snap.Status.ShouldBe(TurnStatus.Failed);
        snap.FailureReason.ShouldBe(reason);
    }

    [Fact]
    public void job_start_end_and_claim_handle_spend_cap_without_fault_or_outage()
    {
        var orgId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);
        var owner = new Person { Id = ownerId, OrgId = orgId, DisplayName = "Ada", Role = OrgRole.Member };
        var agent = new AgentDefinition { Id = "helper", OrgId = orgId, DisplayName = "Helper", Provider = "anthropic", Model = "claude-sonnet-4" };
        var roomId = Room.PrivateRoomId(new PersonId(ownerId), new AgentId("helper"));
        var room = new Room { Id = roomId, OrgId = orgId, Kind = RoomKind.Private, People = [ownerId], Agents = ["helper"] };
        var org = new Organization { Id = orgId, Name = "Test Org" };

        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Owner = ownerId,
            Agent = "helper",
            Name = "Daily Brief",
            TimeZone = "UTC",
            Instruction = "Summarize news",
            Schedule = new JobSchedule("0 9 * * *", null),
            State = JobState.On,
            NextRunAt = now.AddDays(1),
            Run = new JobRun(Guid.NewGuid(), now, now, null, null, now),
        };

        var verdict = SpendCapMessages.VerdictFor(SpendCapScope.OrgDaily);
        var (_, startMsgs) = JobRuns.Start(job, jobsPaused: false, owner, agent, room, null, 1_000_000, now, verdict);
        job.Last.ShouldNotBeNull();
        job.Last!.Outcome.ShouldBe(JobOutcomes.OverBudget);
        job.Last.Error!.ShouldContain(SpendCapMessages.OrgDailyTurn);
        job.Last.Error!.ShouldNotContain("$");
        job.FaultStreak.ShouldBe(0);
        job.Run.ShouldBeNull();
        startMsgs.ShouldNotBeEmpty();

        // Second block on the same UTC day suppresses duplicate notice.
        job.Run = new JobRun(Guid.NewGuid(), now.AddHours(1), now.AddHours(1), null, null, now.AddHours(1));
        var (_, secondMsgs) = JobRuns.Start(job, jobsPaused: false, owner, agent, room, null, 1_000_000, now.AddHours(1), verdict);
        secondMsgs.ShouldBeEmpty();

        // Mid-run TurnFailed with spend_cap reason closes as OverBudget with zero outage/fault streak.
        var midTurnId = Guid.NewGuid();
        var midJob = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Owner = ownerId,
            Agent = "helper",
            Name = "One-shot Brief",
            TimeZone = "UTC",
            Instruction = "Do task",
            Schedule = new JobSchedule(null, now),
            State = JobState.On,
            NextRunAt = null,
            Attempt = 0,
            Run = new JobRun(Guid.NewGuid(), now, now.AddHours(-2), midTurnId, null, now.AddHours(-2)),
        };
        var failedTurn = new TurnRecord
        {
            Id = midTurnId,
            ThreadId = Guid.NewGuid(),
            Status = TurnStatus.Failed,
            FailureReason = SpendCapMessages.FailureReasonFor(SpendCapScope.PersonMonthly),
            StartedAt = now.AddMinutes(-1),
        };
        var scene = new JobScene(org, owner, agent, room, null, null);
        var (_, endOps, _) = JobRuns.Claim(midJob, failedTurn, null, scene, TimeSpan.FromHours(30), now);
        midJob.Last!.Outcome.ShouldBe(JobOutcomes.OverBudget);
        midJob.FaultStreak.ShouldBe(0);
        midJob.Attempt.ShouldBe(0);
        midJob.State.ShouldBe(JobState.Done);
        endOps.ShouldNotContain(op => op.ToString()!.Contains("JobOutage"));
    }

    [Fact]
    public void optional_trailing_record_parameters_default_to_null()
    {
        var req = new AdvisorRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "ada", "q", null, "tool");
        req.PersonId.ShouldBeNull();

        var target = new VoiceProviderTarget("https://api.openai.com/v1", "sk-test");
        target.ProviderSlug.ShouldBeNull();
        target.ResolvedKind.ShouldBeNull();
    }

    [Fact]
    public void override_specificity_matches_most_specific_first()
    {
        var catchAll = new ModelPriceOverride("*", "*", 99m, 0m, 99m);
        var modelOnly = new ModelPriceOverride("*", "custom-x", 50m, 0m, 50m);
        var providerOnly = new ModelPriceOverride("acme", "*", 25m, 0m, 25m);
        var exactBoth = new ModelPriceOverride("acme", "custom-x", 0m, 0m, 0m);

        // Listed least-specific-first so a naive first-match loop would fail every assertion.
        ModelPriceOverride[] list = [catchAll, modelOnly, providerOnly, exactBoth];

        // exact+exact wins over exact+*, *+exact, and *+*.
        ModelPricingCatalog.IsFreeCall("acme", "custom-x", list).ShouldBeTrue();
        var (r1, s1) = ModelPricingCatalog.Resolve("acme", "custom-x", list);
        s1.ShouldBe("override");
        r1.ShouldBe(ModelPricingCatalog.Zero);

        // exact+* wins over *+exact and *+*.
        ModelPricingCatalog.IsFreeCall("acme", "other-model", list).ShouldBeFalse();
        var (r2, s2) = ModelPricingCatalog.Resolve("acme", "other-model", list);
        s2.ShouldBe("override");
        r2!.InputPerMillionUsd.ShouldBe(25m);

        // exact+* also beats *+exact when both match.
        ModelPriceOverride[] noExact = [catchAll, modelOnly, providerOnly];
        var (r3, s3) = ModelPricingCatalog.Resolve("acme", "custom-x", noExact);
        s3.ShouldBe("override");
        r3!.InputPerMillionUsd.ShouldBe(25m);

        // *+exact wins over *+*.
        var (r4, s4) = ModelPricingCatalog.Resolve("other-provider", "custom-x", list);
        s4.ShouldBe("override");
        r4!.InputPerMillionUsd.ShouldBe(50m);

        // *+* catches remaining pairs.
        var (r5, s5) = ModelPricingCatalog.Resolve("other-provider", "other-model", list);
        s5.ShouldBe("override");
        r5!.InputPerMillionUsd.ShouldBe(99m);
    }

    [Fact]
    public async Task resolve_call_hints_fills_missing_partial_hint_fields()
    {
        var hints = new StubPricingHints(new ProviderPricingHint("ollama", "http://127.0.0.1:11434/v1"));

        // Missing BaseUrl only -> looks up hint and preserves caller's Kind.
        var (kind1, url1) = await MartenSpendCapEnforcer.ResolveCallHintsAsync(
            "local-p", providerKind: "openai-compatible", providerBaseUrl: null, hints, CancellationToken.None);
        kind1.ShouldBe("openai-compatible");
        url1.ShouldBe("http://127.0.0.1:11434/v1");
        hints.Calls.ShouldBe(1);

        // Missing Kind only -> looks up hint and preserves caller's BaseUrl.
        var (kind2, url2) = await MartenSpendCapEnforcer.ResolveCallHintsAsync(
            "local-p", providerKind: null, providerBaseUrl: "http://192.168.1.10:8000/v1", hints, CancellationToken.None);
        kind2.ShouldBe("ollama");
        url2.ShouldBe("http://192.168.1.10:8000/v1");
        hints.Calls.ShouldBe(2);

        // Both provided -> skips lookup.
        var (kind3, url3) = await MartenSpendCapEnforcer.ResolveCallHintsAsync(
            "local-p", providerKind: "openai-compatible", providerBaseUrl: "https://api.example.com/v1", hints, CancellationToken.None);
        kind3.ShouldBe("openai-compatible");
        url3.ShouldBe("https://api.example.com/v1");
        hints.Calls.ShouldBe(2);

        // Blank provider -> skips lookup.
        var (kind4, url4) = await MartenSpendCapEnforcer.ResolveCallHintsAsync(
            " ", providerKind: null, providerBaseUrl: null, hints, CancellationToken.None);
        kind4.ShouldBeNull();
        url4.ShouldBeNull();
        hints.Calls.ShouldBe(2);
    }

    private sealed class StubPricingHints(ProviderPricingHint hint) : IProviderPricingHints
    {
        public int Calls { get; private set; }

        public Task<ProviderPricingHint> GetProviderHintAsync(string provider, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(hint);
        }

        public Task<IReadOnlyDictionary<string, ProviderPricingHint>> GetProviderHintsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, ProviderPricingHint>>(
                new Dictionary<string, ProviderPricingHint>(StringComparer.OrdinalIgnoreCase));
    }
}
