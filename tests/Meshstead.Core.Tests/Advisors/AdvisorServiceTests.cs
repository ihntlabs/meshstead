using System.Reflection;
using System.Text.Json;
using Marten;
using Meshstead.Advisors;
using Meshstead.Agent.Advisors;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Meshstead.Core.Tests.Advisors;

public class AdvisorServiceTests
{
    private static readonly Guid OrgId = Guid.Parse("10000000-0000-0000-0000-000000000010");
    private static readonly Guid OtherOrgId = Guid.Parse("10000000-0000-0000-0000-000000000099");
    private static readonly Guid ThreadId = Guid.Parse("20000000-0000-0000-0000-000000000010");
    private static readonly Guid TurnId = Guid.Parse("30000000-0000-0000-0000-000000000010");
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private static AgentDefinition MakeAgent(ProviderChoice? escalation = null, Guid? orgId = null) => new()
    {
        Id = "builder",
        OrgId = orgId ?? OrgId,
        DisplayName = "Builder",
        Provider = "local",
        Model = "qwen3-coder",
        EscalationModel = escalation,
    };

    private static AdvisorRequest MakeRequest(
        string question = "How should I fix this?",
        string? context = "Stack frame summary",
        string purpose = AdvisorLimits.PurposeTool,
        Guid? orgId = null,
        string agentId = "builder") => new(
        orgId ?? OrgId,
        ThreadId,
        TurnId,
        agentId,
        question,
        context,
        purpose);

    [Fact]
    public async Task returns_not_configured_when_agent_missing_wrong_org_or_no_escalation_model()
    {
        var clock = new FixedTimeProvider(FixedNow);
        var skips = new ProviderSkips(clock);
        var factory = new RecordingFactory(_ => new RecordingChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "unused"))));

        // Missing agent
        var svcMissing = new AdvisorService(FakeStore.Create(agent: null), factory, [], skips, clock, NullLogger<AdvisorService>.Instance);
        (await svcMissing.AdviseAsync(MakeRequest())).Succeeded.ShouldBeFalse();
        (await svcMissing.AdviseAsync(MakeRequest())).RefusalOrError!.ShouldContain("No escalation/advisor model");
        factory.CreatedAgents.ShouldBeEmpty();

        // Wrong org
        var svcWrongOrg = new AdvisorService(FakeStore.Create(MakeAgent(new ProviderChoice("anthropic", "claude-opus"), OtherOrgId)), factory, [], skips, clock, NullLogger<AdvisorService>.Instance);
        var wrongOrgRes = await svcWrongOrg.AdviseAsync(MakeRequest());
        wrongOrgRes.Succeeded.ShouldBeFalse();
        wrongOrgRes.RefusalOrError!.ShouldContain("No escalation/advisor model");
        factory.CreatedAgents.ShouldBeEmpty();

        // No EscalationModel
        var svcNoEsc = new AdvisorService(FakeStore.Create(MakeAgent(escalation: null)), factory, [], skips, clock, NullLogger<AdvisorService>.Instance);
        var noEscRes = await svcNoEsc.AdviseAsync(MakeRequest());
        noEscRes.Succeeded.ShouldBeFalse();
        noEscRes.RefusalOrError!.ShouldContain("No escalation/advisor model");
        factory.CreatedAgents.ShouldBeEmpty();
    }

    [Fact]
    public async Task returns_failed_when_escalation_model_is_skipped()
    {
        var clock = new FixedTimeProvider(FixedNow);
        var skips = new ProviderSkips(clock);
        skips.Fail("anthropic", "claude-opus", FallbackReason.UsageLimit);
        var factory = new RecordingFactory(_ => new RecordingChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "unused"))));

        var svc = new AdvisorService(
            FakeStore.Create(MakeAgent(new ProviderChoice("anthropic", "claude-opus"))),
            factory,
            [],
            skips,
            clock,
            NullLogger<AdvisorService>.Instance);

        var res = await svc.AdviseAsync(MakeRequest());
        res.Succeeded.ShouldBeFalse();
        res.Provider.ShouldBe("anthropic");
        res.Model.ShouldBe("claude-opus");
        res.RefusalOrError!.ShouldContain("temporarily unavailable");
        factory.CreatedAgents.ShouldBeEmpty();
    }

    [Fact]
    public async Task enforces_toolless_options_scrubs_secrets_and_invisible_unicode_and_records_usage()
    {
        const string heldSecret = "super-secret-token-value-987654321";
        var clock = new FixedTimeProvider(FixedNow);
        var skips = new ProviderSkips(clock);
        var storedRecords = new List<BackgroundProviderCallRecord>();
        var store = FakeStore.Create(MakeAgent(new ProviderChoice("anthropic", "claude-sonnet-4")), storedRecords);

        ChatOptions? capturedOptions = null;
        IList<ChatMessage>? capturedMessages = null;
        var fakeClient = new RecordingChatClient((msgs, opts) =>
        {
            capturedMessages = msgs;
            capturedOptions = opts;
            var reply = $"Use retry backoff; avoid {heldSecret} and s\u200Bk-proj-1234567890abcdef1234567890\u202E and clean\u200Btext.";
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, reply))
            {
                Usage = new UsageDetails
                {
                    InputTokenCount = 320,
                    OutputTokenCount = 140,
                    CachedInputTokenCount = 64,
                },
            };
        });
        var factory = new RecordingFactory(_ => fakeClient);
        var secrets = new IKnownSecrets[] { new StaticSecrets([heldSecret]) };

        var svc = new AdvisorService(store, factory, secrets, skips, clock, NullLogger<AdvisorService>.Instance);
        var req = MakeRequest(
            question: $"Why does auth fail with s\u200B{heldSecret[1..]}?",
            context: $"header=Bearer {heldSecret}\u202E\nkey=sk-proj-abcdef1234567890abcdef1234567890",
            purpose: AdvisorLimits.PurposeTool);

        var res = await svc.AdviseAsync(req);

        res.Succeeded.ShouldBeTrue();
        res.Provider.ShouldBe("anthropic");
        res.Model.ShouldBe("claude-sonnet-4");
        res.Guidance.ShouldNotBeNull();
        res.Guidance!.ShouldNotContain(heldSecret);
        res.Guidance.ShouldNotContain("sk-proj-1234567890abcdef1234567890");
        InvisibleUnicode.ContainsInvisible(res.Guidance).ShouldBeFalse();
        res.Guidance.ShouldContain("Use retry backoff");
        res.Guidance.ShouldContain("cleantext.");

        // Escalated model chosen, primary untouched
        factory.CreatedAgents.ShouldHaveSingleItem();
        factory.CreatedAgents[0].Provider.ShouldBe("anthropic");
        factory.CreatedAgents[0].Model.ShouldBe("claude-sonnet-4");

        // Strictly toolless + output token cap
        capturedOptions.ShouldNotBeNull();
        capturedOptions!.Tools.ShouldBeNull();
        capturedOptions.MaxOutputTokens.ShouldBe(AdvisorLimits.MaxOutputTokens);

        // Input scrubbed + sanitized before hitting provider
        capturedMessages.ShouldNotBeNull();
        var userPrompt = capturedMessages!.Last().Text ?? "";
        userPrompt.ShouldNotContain(heldSecret);
        userPrompt.ShouldNotContain("sk-proj-abcdef1234567890abcdef1234567890");
        InvisibleUnicode.ContainsInvisible(userPrompt).ShouldBeFalse();

        // Spend accounting recorded
        var usage = storedRecords.ShouldHaveSingleItem();
        usage.OrgId.ShouldBe(OrgId);
        usage.ThreadId.ShouldBe(ThreadId);
        usage.Agent.ShouldBe("builder");
        usage.Purpose.ShouldBe("advisor:tool");
        usage.Provider.ShouldBe("anthropic");
        usage.Model.ShouldBe("claude-sonnet-4");
        usage.InputTokens.ShouldBe(320);
        usage.OutputTokens.ShouldBe(140);
        usage.CachedInputTokens.ShouldBe(64);
        usage.At.ShouldBe(FixedNow);
    }

    [Fact]
    public async Task fails_closed_without_calling_provider_when_secret_listing_throws()
    {
        var clock = new FixedTimeProvider(FixedNow);
        var skips = new ProviderSkips(clock);
        var factory = new RecordingFactory(_ => new RecordingChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "should not run"))));
        var svc = new AdvisorService(
            FakeStore.Create(MakeAgent(new ProviderChoice("anthropic", "claude-sonnet-4"))),
            factory,
            [new ThrowingSecrets()],
            skips,
            clock,
            NullLogger<AdvisorService>.Instance);

        var res = await svc.AdviseAsync(MakeRequest());
        res.Succeeded.ShouldBeFalse();
        res.RefusalOrError.ShouldBe(SecretForms.PromptNotChecked);
        factory.CreatedAgents.ShouldBeEmpty();
    }

    [Fact]
    public async Task succeeds_even_when_usage_recording_throws()
    {
        var clock = new FixedTimeProvider(FixedNow);
        var skips = new ProviderSkips(clock);
        var store = FakeStore.Create(MakeAgent(new ProviderChoice("anthropic", "claude-sonnet-4")), throwOnSave: true);
        var factory = new RecordingFactory(_ => new RecordingChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Try binary search."))));

        var svc = new AdvisorService(store, factory, [], skips, clock, NullLogger<AdvisorService>.Instance);
        var res = await svc.AdviseAsync(MakeRequest());

        res.Succeeded.ShouldBeTrue();
        res.Guidance.ShouldBe("Try binary search.");
    }

    [Fact]
    public async Task returns_failed_when_provider_returns_empty_or_throws()
    {
        var clock = new FixedTimeProvider(FixedNow);
        var skips = new ProviderSkips(clock);
        var store = FakeStore.Create(MakeAgent(new ProviderChoice("anthropic", "claude-sonnet-4")));

        var emptySvc = new AdvisorService(
            store,
            new RecordingFactory(_ => new RecordingChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "   ")))),
            [], skips, clock, NullLogger<AdvisorService>.Instance);
        var emptyRes = await emptySvc.AdviseAsync(MakeRequest());
        emptyRes.Succeeded.ShouldBeFalse();
        emptyRes.RefusalOrError!.ShouldContain("empty response");

        var throwingSvc = new AdvisorService(
            store,
            new RecordingFactory(_ => new RecordingChatClient(_ => throw new InvalidOperationException("boom"))),
            [], skips, clock, NullLogger<AdvisorService>.Instance);
        var errRes = await throwingSvc.AdviseAsync(MakeRequest());
        errRes.Succeeded.ShouldBeFalse();
        errRes.RefusalOrError!.ShouldContain("InvalidOperationException");
    }

    [Fact]
    public void model_routing_policy_and_admin_tool_schema_include_use_advisor_before_escalation()
    {
        var advisorOnly = new ModelRoutingPolicy
        {
            Enabled = true,
            EscalateOnHighEffort = false,
            EscalateOnDoomLoop = false,
            EscalateOnVerificationFailure = false,
            EscalateOnContextOverflow = false,
            EscalateOnComplexTask = false,
            UseAdvisorBeforeEscalation = true,
        };
        advisorOnly.HasAnyTrigger.ShouldBeTrue();
        AgentValidation.CheckModelRouting(advisorOnly, new ProviderChoice("anthropic", "claude-opus")).ShouldBeNull();

        var noneEnabled = advisorOnly with { UseAdvisorBeforeEscalation = false };
        noneEnabled.HasAnyTrigger.ShouldBeFalse();

        using var schema = JsonDocument.Parse(new AdminManageAgentTool().Definition.ParametersSchema);
        var routingProps = schema.RootElement.GetProperty("properties").GetProperty("model_routing").GetProperty("properties");
        routingProps.GetProperty("use_advisor_before_escalation").GetProperty("type").GetString().ShouldBe("boolean");
    }

    [Fact]
    public void turn_record_projection_records_advisor_interjection_and_guidance()
    {
        var proj = new TurnRecordProjection();
        var evt = new TurnStepDecided(
            TurnId, 2, Guid.NewGuid(), "builder", null, [], null, FixedNow,
            VerificationNudge: true,
            AdvisorInterjected: true,
            AdvisorGuidance: "Run dotnet test before finalizing.");

        var wrapped = new JasperFx.Events.Event<TurnStepDecided>(evt) { StreamId = ThreadId };
        var record = proj.Evolve(new TurnRecord { Id = TurnId, ThreadId = ThreadId }, TurnId, wrapped);

        record.VerificationNudged.ShouldBeTrue();
        record.AdvisorInterjected.ShouldBeTrue();
        record.LastAdvisorGuidance.ShouldBe("Run dotnet test before finalizing.");

        // Site A (doom-loop interjection, VerificationNudge = false) must NOT leak guidance into LastAdvisorGuidance.
        var siteAEvt = new TurnStepDecided(
            TurnId, 1, Guid.NewGuid(), "builder", null, [], null, FixedNow,
            VerificationNudge: false,
            AdvisorInterjected: true,
            AdvisorGuidance: "Stop repeating the failing tool call.");
        var siteARecord = proj.Evolve(
            new TurnRecord { Id = TurnId, ThreadId = ThreadId },
            TurnId,
            new JasperFx.Events.Event<TurnStepDecided>(siteAEvt) { StreamId = ThreadId });

        siteARecord.VerificationNudged.ShouldBeFalse();
        siteARecord.AdvisorInterjected.ShouldBeTrue();
        siteARecord.LastAdvisorGuidance.ShouldBeNull();
    }

    [Fact]
    public void advisor_interjection_helper_enforces_single_shot_and_never_includes_raw_tool_output()
    {
        var advisor = new StubAdvisorService();
        var agent = MakeAgent(new ProviderChoice("anthropic", "claude-sonnet-4"));
        agent.ModelRouting = new ModelRoutingPolicy { Enabled = true, UseAdvisorBeforeEscalation = true };
        var record = new TurnRecord { Id = TurnId, ThreadId = ThreadId };

        AdvisorInterjectionHelper.CanInterject(advisor, agent, isEscalated: false, record).ShouldBeTrue();
        AdvisorInterjectionHelper.CanInterject(null, agent, isEscalated: false, record).ShouldBeFalse();
        AdvisorInterjectionHelper.CanInterject(advisor, agent, isEscalated: true, record).ShouldBeFalse();
        AdvisorInterjectionHelper.CanInterject(advisor, agent, isEscalated: false, record, alreadyAttemptedThisStep: true).ShouldBeFalse();
        AdvisorInterjectionHelper.CanInterject(advisor, agent, isEscalated: false, new TurnRecord { AdvisorInterjected = true }).ShouldBeFalse();

        var step = new TurnStepRecord
        {
            Id = TurnStepRecord.IdFor(TurnId, 1),
            TurnId = TurnId,
            Step = 1,
            Calls =
            [
                new StepCall
                {
                    CallId = "c1",
                    Tool = "terminal",
                    State = StepCallState.Done,
                    Outcome = ToolOutcome.Failed,
                    ArgumentsJson = """{"command":"echo hi"}""",
                    Content = "RAW_UNTRUSTED_STDOUT_MUST_NOT_LEAK",
                },
            ],
        };

        var doomReq = AdvisorInterjectionHelper.BuildDoomLoopRequest(
            OrgId, ThreadId, TurnId, "builder",
            new DoomLoopVerdict(DoomLoopAction.Nudge, DoomLoopKind.RepeatedFailures, 2, "terminal", "nudge", ""),
            [step], [step]);
        doomReq.Purpose.ShouldBe(AdvisorLimits.PurposeInterjection);
        doomReq.Context.ShouldNotBeNull();
        doomReq.Context!.ShouldContain("terminal (Failed)");
        doomReq.Context.ShouldNotContain("RAW_UNTRUSTED_STDOUT_MUST_NOT_LEAK");

        var verifyReq = AdvisorInterjectionHelper.BuildVerificationRequest(
            OrgId, ThreadId, TurnId, "builder",
            ["src/App.cs"],
            new VerificationFailure("verification command exited with code 1", ["src/App.cs"]),
            ["dotnet test"],
            [step]);
        verifyReq.Purpose.ShouldBe(AdvisorLimits.PurposeInterjection);
        verifyReq.Context.ShouldNotBeNull();
        verifyReq.Context!.ShouldContain("src/App.cs");
        verifyReq.Context.ShouldContain("dotnet test");
        verifyReq.Context.ShouldNotContain("RAW_UNTRUSTED_STDOUT_MUST_NOT_LEAK");
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StaticSecrets(IReadOnlyList<string> values) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult(values);
    }

    private sealed class ThrowingSecrets : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
            throw new InvalidOperationException("secret store unavailable");
    }

    private sealed class StubAdvisorService : IAdvisorService
    {
        public Task<AdvisorResult> AdviseAsync(AdvisorRequest request, CancellationToken ct = default) =>
            Task.FromResult(AdvisorResult.Ok("ok"));
    }

    private sealed class RecordingFactory(Func<AgentDefinition, IChatClient> create) : IAgentChatClientFactory
    {
        public List<AgentDefinition> CreatedAgents { get; } = [];

        public Task<bool> HasProviderAsync(string provider, CancellationToken ct) => Task.FromResult(true);

        public Task<IChatClient> CreateAsync(AgentDefinition agent, CancellationToken ct)
        {
            CreatedAgents.Add(agent);
            return Task.FromResult(create(agent));
        }

        public Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct) =>
            Task.FromResult(new ProviderModels([]));

        public Task<int?> ContextWindowAsync(string provider, string model, CancellationToken ct) =>
            Task.FromResult<int?>(null);
    }

    private sealed class RecordingChatClient(Func<IList<ChatMessage>, ChatOptions?, ChatResponse> respond) : IChatClient
    {
        public RecordingChatClient(Func<IList<ChatMessage>, ChatResponse> respond)
            : this((m, _) => respond(m)) { }

        public ChatClientMetadata Metadata { get; } = new("recording");

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(respond(messages.ToList(), options));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static class FakeStore
    {
        public static IDocumentStore Create(
            AgentDefinition? agent,
            List<BackgroundProviderCallRecord>? saved = null,
            bool throwOnSave = false)
        {
            var querySession = DispatchProxy.Create<IQuerySession, QueryProxy>();
            ((QueryProxy)(object)querySession).Agent = agent;

            var docSession = DispatchProxy.Create<IDocumentSession, DocSessionProxy>();
            var docProxy = (DocSessionProxy)(object)docSession;
            docProxy.Saved = saved ?? [];
            docProxy.ThrowOnSave = throwOnSave;

            var store = DispatchProxy.Create<IDocumentStore, StoreProxy>();
            var storeProxy = (StoreProxy)(object)store;
            storeProxy.Query = querySession;
            storeProxy.Doc = docSession;
            return store;
        }

        private class StoreProxy : DispatchProxy
        {
            public IQuerySession Query { get; set; } = null!;
            public IDocumentSession Doc { get; set; } = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
            {
                nameof(IDocumentStore.QuerySession) => Query,
                nameof(IDocumentStore.LightweightSession) => Doc,
                _ => throw new NotSupportedException($"Unexpected IDocumentStore call: {targetMethod?.Name}"),
            };
        }

        private class QueryProxy : DispatchProxy
        {
            public AgentDefinition? Agent { get; set; }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
            {
                nameof(IDisposable.Dispose) => null,
                nameof(IAsyncDisposable.DisposeAsync) => ValueTask.CompletedTask,
                nameof(IQuerySession.LoadAsync) when targetMethod.GetGenericArguments() is [var t] && t == typeof(AgentDefinition) =>
                    Task.FromResult(Agent is not null && string.Equals(Agent.Id, args?[0] as string, StringComparison.Ordinal) ? Agent : null),
                _ => throw new NotSupportedException($"Unexpected IQuerySession call: {targetMethod?.Name}"),
            };
        }

        private class DocSessionProxy : DispatchProxy
        {
            public List<BackgroundProviderCallRecord> Saved { get; set; } = [];
            public bool ThrowOnSave { get; set; }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
            {
                nameof(IDisposable.Dispose) => null,
                nameof(IAsyncDisposable.DisposeAsync) => ValueTask.CompletedTask,
                nameof(IDocumentOperations.Store) when args?[0] is BackgroundProviderCallRecord[] arr => StoreMany(arr),
                nameof(IDocumentOperations.Store) when args?[0] is BackgroundProviderCallRecord single => StoreOne(single),
                nameof(IDocumentSession.SaveChangesAsync) => ThrowOnSave
                    ? Task.FromException(new InvalidOperationException("db write failed"))
                    : Task.CompletedTask,
                _ => throw new NotSupportedException($"Unexpected IDocumentSession call: {targetMethod?.Name}"),
            };

            private object? StoreOne(BackgroundProviderCallRecord rec)
            {
                Saved.Add(rec);
                return null;
            }

            private object? StoreMany(BackgroundProviderCallRecord[] recs)
            {
                Saved.AddRange(recs);
                return null;
            }
        }
    }
}
