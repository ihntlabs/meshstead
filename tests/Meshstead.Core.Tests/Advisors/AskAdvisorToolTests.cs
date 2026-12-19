using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using Marten;
using Meshstead.Advisors;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.Advisors;
using Meshstead.Tools.CodeMode;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Core.Tests.Advisors;

public class AskAdvisorToolTests
{
    private static readonly OrgId TestOrg = new(Guid.Parse("10000000-0000-0000-0000-000000000001"));
    private static readonly RoomId TestRoom = new(Guid.Parse("20000000-0000-0000-0000-000000000001"));
    private static readonly ThreadId TestThread = new(Guid.Parse("30000000-0000-0000-0000-000000000001"));
    private static readonly TurnId TestTurn = new(Guid.Parse("40000000-0000-0000-0000-000000000001"));
    private static readonly PersonId TestPerson = new(Guid.Parse("50000000-0000-0000-0000-000000000001"));
    private static readonly AgentId TestAgent = new("builder");

    private static TurnContext MakeContext() => new(
        TestOrg,
        TestRoom,
        TestThread,
        TestPerson,
        new HashSet<PersonId> { TestPerson },
        TestAgent,
        TestAgent,
        [new Initiator(InitiatorKind.Person, TestPerson.Value.ToString())],
        TestTurn);

    private static ServiceProvider BuildServices(
        IAdvisorService? advisor = null,
        TurnRecord? turn = null,
        IReadOnlyList<TurnStepRecord>? steps = null,
        ToolCallScope? scope = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateFakeDocumentStore(turn, steps ?? []));
        if (advisor is not null)
            services.AddSingleton(advisor);
        if (scope is not null)
            services.AddSingleton(scope);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void definition_and_registration_match_read_only_orchestration_contract()
    {
        var tool = new AskAdvisorTool();
        var def = tool.Definition;

        def.Name.ShouldBe("ask_advisor");
        def.Effect.ShouldBe(ToolEffect.Read);
        def.Group.ShouldBe(ToolGroups.Orchestration);
        def.Timeout.ShouldBe(TimeSpan.FromSeconds(50));
        ToolLimits.IsLong(def).ShouldBeFalse();
        def.Description.Length.ShouldBeLessThanOrEqualTo(ToolRegistry.MaxDescriptionChars);

        using var schema = JsonDocument.Parse(def.ParametersSchema);
        var root = schema.RootElement;
        root.GetProperty("type").GetString().ShouldBe("object");
        var props = root.GetProperty("properties");
        props.GetProperty("question").GetProperty("maxLength").GetInt32().ShouldBe(AdvisorLimits.MaxQuestionChars);
        props.GetProperty("context").GetProperty("maxLength").GetInt32().ShouldBe(AdvisorLimits.MaxContextChars);
        root.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(["question"]);

        var config = new ConfigurationBuilder().Build();
        var di = new ServiceCollection().AddMeshsteadTools(config);
        di.Count(d => d.ServiceType == typeof(ITool) && d.ImplementationType == typeof(AskAdvisorTool)).ShouldBe(1);
        di.Count(d => d.ServiceType == typeof(IAdvisorService) && d.ImplementationType == typeof(NoAdvisorService)).ShouldBe(1);

        // Host override before AddMeshsteadTools must win over TryAddSingleton fallback.
        var customAdvisor = new RecordingAdvisorService(_ => AdvisorResult.Ok("use X"));
        var overrideDi = new ServiceCollection();
        overrideDi.AddSingleton<IAdvisorService>(customAdvisor);
        overrideDi.AddMeshsteadTools(config);
        overrideDi.Count(d => d.ServiceType == typeof(IAdvisorService)).ShouldBe(1);
    }

    [Fact]
    public void code_mode_policy_hard_blocks_ask_advisor_even_when_assigned_and_read()
    {
        var policy = new CodeModeToolPolicy();
        var tool = new AskAdvisorTool();
        var lease = CodeModeLease.Mint(
            WorkspaceKey.ForRoom(TestRoom.Value),
            MakeContext(),
            new[] { AskAdvisorTool.Name }.ToFrozenSet(StringComparer.Ordinal),
            DateTimeOffset.UtcNow.AddMinutes(5));
        var org = new Organization { Id = TestOrg.Value, Name = "Test" };

        CodeModeToolPolicy.HardBlockedTools.ShouldContain(AskAdvisorTool.Name);
        CodeModeToolPolicy.IsHardBlocked(AskAdvisorTool.Name, ToolGroups.Orchestration).ShouldBeTrue();

        var decision = policy.EvaluateBuiltIn(AskAdvisorTool.Name, tool, lease, org);
        decision.Allowed.ShouldBeFalse();
        decision.ErrorCode.ShouldBe(CodeModeToolPolicy.BlockedCategory);
    }

    [Fact]
    public void subagent_delegation_policy_strips_ask_advisor_at_depth_one_and_above()
    {
        var parent = new[] { "read_file", AskAdvisorTool.Name, SubagentDelegationPolicy.DelegateTaskToolName };
        var target = new[] { "read_file", AskAdvisorTool.Name, SubagentDelegationPolicy.DelegateTaskToolName };

        // Depth 1 (even below maxDepth=3) must strip ask_advisor while still allowing delegate_task.
        var depth1 = SubagentDelegationPolicy.IntersectTools(parent, target, requestedTools: null, nextDepth: 1, maxDepth: 3);
        depth1.ShouldNotContain(AskAdvisorTool.Name);
        depth1.ShouldContain(SubagentDelegationPolicy.DelegateTaskToolName);
        depth1.ShouldContain("read_file");

        // Depth 2 must also strip ask_advisor.
        var depth2 = SubagentDelegationPolicy.IntersectTools(parent, target, requestedTools: [AskAdvisorTool.Name, "read_file"], nextDepth: 2, maxDepth: 3);
        depth2.ShouldBe(["read_file"]);
    }

    [Fact]
    public async Task invoke_rejects_nested_subagent_execution_even_if_tool_was_invoked_directly()
    {
        var advisor = new RecordingAdvisorService(_ => AdvisorResult.Ok("should not run"));
        var tool = new AskAdvisorTool();

        foreach (var scope in new[]
        {
            new ToolCallScope { DelegationDepth = 1 },
            new ToolCallScope { ParentSubagentRunId = Guid.NewGuid() },
        })
        {
            await using var sp = BuildServices(advisor, scope: scope);
            var res = await tool.InvokeAsync(
                new ToolCall("c1", AskAdvisorTool.Name, """{"question":"Check design?"}"""),
                MakeContext(),
                sp,
                CancellationToken.None);

            res.Outcome.ShouldBe(ToolOutcome.Failed);
            res.Content.ShouldContain("subagent");
        }

        advisor.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task invoke_enforces_three_call_per_turn_cap_across_steps_and_parallel_calls()
    {
        var advisor = new RecordingAdvisorService(req => AdvisorResult.Ok($"Advice for: {req.Question}", "anthropic", "claude-opus-4-6"));
        var tool = new AskAdvisorTool();

        var turn = new TurnRecord { Id = TestTurn.Value, Step = 2 };
        var steps = new[]
        {
            new TurnStepRecord
            {
                Id = TurnStepRecord.IdFor(TestTurn.Value, 1),
                TurnId = TestTurn.Value,
                Step = 1,
                Calls =
                [
                    new StepCall { CallId = "c1", Tool = AskAdvisorTool.Name, State = StepCallState.Done },
                    new StepCall { CallId = "c2", Tool = "read_file", State = StepCallState.Done },
                    new StepCall { CallId = "c3", Tool = AskAdvisorTool.Name, State = StepCallState.Done },
                ],
            },
            new TurnStepRecord
            {
                Id = TurnStepRecord.IdFor(TestTurn.Value, 2),
                TurnId = TestTurn.Value,
                Step = 2,
                Calls =
                [
                    new StepCall { CallId = "c4", Tool = AskAdvisorTool.Name, State = StepCallState.Running },
                    new StepCall { CallId = "c5", Tool = AskAdvisorTool.Name, State = StepCallState.Running },
                ],
            },
        };

        // Call 3 of 3 (c4 in step 2 has 2 prior calls in step 1): ALLOWED.
        await using (var sp = BuildServices(advisor, turn, steps, new ToolCallScope { Step = 2, CallId = "c4" }))
        {
            var res = await tool.InvokeAsync(
                new ToolCall("c4", AskAdvisorTool.Name, """{"question":"Third question"}"""),
                MakeContext(),
                sp,
                CancellationToken.None);

            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
            res.Content.ShouldStartWith("[Advisor: claude-opus-4-6]\n");
            res.Content.ShouldContain("Advice for: Third question");
        }

        // Call 4 of 3 (c5 in step 2 has 3 prior calls: c1, c3, c4): BLOCKED.
        await using (var sp = BuildServices(advisor, turn, steps, new ToolCallScope { Step = 2, CallId = "c5" }))
        {
            var res = await tool.InvokeAsync(
                new ToolCall("c5", AskAdvisorTool.Name, """{"question":"Fourth question"}"""),
                MakeContext(),
                sp,
                CancellationToken.None);

            res.Outcome.ShouldBe(ToolOutcome.Failed);
            res.Content.ShouldContain("3 per turn");
        }

        advisor.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task invoke_validates_question_and_context_bounds()
    {
        var advisor = new RecordingAdvisorService(_ => AdvisorResult.Ok("ok"));
        var tool = new AskAdvisorTool();
        await using var sp = BuildServices(advisor);

        var badPayloads = new[]
        {
            "not-json",
            "[]",
            "{}",
            """{"question":"   "}""",
            """{"question":123}""",
            JsonSerializer.Serialize(new { question = new string('q', AdvisorLimits.MaxQuestionChars + 1) }),
            """{"question":"valid","context":42}""",
            JsonSerializer.Serialize(new { question = "valid", context = new string('c', AdvisorLimits.MaxContextChars + 1) }),
        };

        foreach (var payload in badPayloads)
        {
            var res = await tool.InvokeAsync(
                new ToolCall("c1", AskAdvisorTool.Name, payload),
                MakeContext(),
                sp,
                CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Failed, $"Expected failure for payload: {payload}");
        }

        advisor.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task invoke_returns_graceful_failure_when_advisor_is_unconfigured_or_throws()
    {
        var tool = new AskAdvisorTool();

        // No IAdvisorService registered -> falls back to NoAdvisorService.
        await using (var sp = BuildServices(advisor: null))
        {
            var res = await tool.InvokeAsync(
                new ToolCall("c1", AskAdvisorTool.Name, """{"question":"Need help?"}"""),
                MakeContext(),
                sp,
                CancellationToken.None);

            res.Outcome.ShouldBe(ToolOutcome.Failed);
            res.Content.ShouldContain("No escalation/advisor model is configured");
        }

        // Throwing IAdvisorService -> caught and returned as clean ToolResult.Fail.
        var throwing = new RecordingAdvisorService(_ => throw new InvalidOperationException("provider down"));
        await using (var sp = BuildServices(throwing))
        {
            var res = await tool.InvokeAsync(
                new ToolCall("c2", AskAdvisorTool.Name, """{"question":"Need help?"}"""),
                MakeContext(),
                sp,
                CancellationToken.None);

            res.Outcome.ShouldBe(ToolOutcome.Failed);
            res.Content.ShouldContain("provider down");
        }
    }

    [Fact]
    public async Task invoke_happy_path_forwards_request_and_formats_guidance()
    {
        var advisor = new RecordingAdvisorService(_ => AdvisorResult.Ok("  Split into two steps.  ", "openai", "gpt-5.4", 120));
        var tool = new AskAdvisorTool();
        await using var sp = BuildServices(advisor);

        var res = await tool.InvokeAsync(
            new ToolCall("c1", AskAdvisorTool.Name, """{"question":"  How to structure?  ","context":"  class Foo {}  "}"""),
            MakeContext(),
            sp,
            CancellationToken.None);

        res.Outcome.ShouldBe(ToolOutcome.Succeeded);
        res.Content.ShouldBe("[Advisor: gpt-5.4]\nSplit into two steps.");
        res.Visibility.ShouldBe(Visibility.Of(Scope.Room(TestRoom)));

        var req = advisor.Requests.ShouldHaveSingleItem();
        req.OrgId.ShouldBe(TestOrg.Value);
        req.ThreadId.ShouldBe(TestThread.Value);
        req.TurnId.ShouldBe(TestTurn.Value);
        req.AgentId.ShouldBe(TestAgent.Value);
        req.Question.ShouldBe("How to structure?");
        req.Context.ShouldBe("class Foo {}");
        req.Purpose.ShouldBe(AdvisorLimits.PurposeTool);
    }

    [Fact]
    public async Task invoke_formats_guidance_without_model_name_when_model_is_absent()
    {
        var advisor = new RecordingAdvisorService(_ => AdvisorResult.Ok("Keep it simple."));
        var tool = new AskAdvisorTool();
        await using var sp = BuildServices(advisor);

        var res = await tool.InvokeAsync(
            new ToolCall("c1", AskAdvisorTool.Name, """{"question":"Plan?"}"""),
            MakeContext(),
            sp,
            CancellationToken.None);

        res.Outcome.ShouldBe(ToolOutcome.Succeeded);
        res.Content.ShouldBe("[Advisor]\nKeep it simple.");
    }

    private sealed class RecordingAdvisorService(Func<AdvisorRequest, AdvisorResult> respond) : IAdvisorService
    {
        public List<AdvisorRequest> Requests { get; } = [];

        public Task<AdvisorResult> AdviseAsync(AdvisorRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static IDocumentStore CreateFakeDocumentStore(TurnRecord? turn, IReadOnlyList<TurnStepRecord> steps)
    {
        var session = DispatchProxy.Create<IQuerySession, FakeQuerySessionProxy>();
        var sessionProxy = (FakeQuerySessionProxy)(object)session;
        sessionProxy.Turn = turn;
        sessionProxy.Steps = steps.ToDictionary(s => s.Id, StringComparer.Ordinal);

        var store = DispatchProxy.Create<IDocumentStore, FakeDocumentStoreProxy>();
        var storeProxy = (FakeDocumentStoreProxy)(object)store;
        storeProxy.Session = session;
        return store;
    }

    private class FakeDocumentStoreProxy : DispatchProxy
    {
        public IQuerySession Session { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IDocumentStore.QuerySession)
                ? Session
                : throw new NotSupportedException($"Unexpected IDocumentStore call: {targetMethod?.Name}");
    }

    private class FakeQuerySessionProxy : DispatchProxy
    {
        public TurnRecord? Turn { get; set; }
        public Dictionary<string, TurnStepRecord> Steps { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IDisposable.Dispose):
                    return null;
                case nameof(IAsyncDisposable.DisposeAsync):
                    return ValueTask.CompletedTask;
                case nameof(IQuerySession.LoadAsync) when targetMethod.GetGenericArguments() is [var t] && t == typeof(TurnRecord):
                {
                    var id = (Guid)args![0]!;
                    return Task.FromResult(Turn is not null && Turn.Id == id ? Turn : null);
                }
                case nameof(IQuerySession.LoadManyAsync) when targetMethod.GetGenericArguments() is [var t] && t == typeof(TurnStepRecord):
                {
                    var ids = args?.FirstOrDefault(a => a is IEnumerable<string>) as IEnumerable<string> ?? [];
                    IReadOnlyList<TurnStepRecord> found = ids
                        .Where(Steps.ContainsKey)
                        .Select(id => Steps[id])
                        .ToList();
                    return Task.FromResult(found);
                }
                default:
                    throw new NotSupportedException($"Unexpected IQuerySession call: {targetMethod?.Name}");
            }
        }
    }
}
