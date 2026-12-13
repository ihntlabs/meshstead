using System.Net;
using System.Text;
using System.Text.Json;
using JasperFx.Events;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Providers.Anthropic;
using Meshstead.Providers.ChatGpt;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using AiReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort;
using AgentReasoningEffort = Meshstead.Agents.ReasoningEffort;

namespace Meshstead.Core.Tests.Turns;

public class ReasoningEffortTests
{
    [Fact]
    public void agent_definition_fallback_copy_preserves_default_reasoning_effort()
    {
        var agent = new AgentDefinition
        {
            Id = "jules",
            DisplayName = "Jules",
            Provider = "anthropic",
            Model = "claude-sonnet-4-20250514",
            DefaultReasoningEffort = AgentReasoningEffort.High,
            Fallbacks = [new ProviderChoice("openai", "o3")],
        };

        agent.On(0).DefaultReasoningEffort.ShouldBe(AgentReasoningEffort.High);
        agent.On(1).DefaultReasoningEffort.ShouldBe(AgentReasoningEffort.High);
    }

    [Fact]
    public void turn_record_projection_records_reasoning_effort_from_turn_started()
    {
        var projection = new TurnRecordProjection();
        var turnId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var speaker = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var started = new TurnStarted(turnId, speaker, "jules", triggerId, TurnMode.Required, now,
            ReasoningEffort: AgentReasoningEffort.Medium);
        var ev = new Event<TurnStarted>(started) { StreamId = threadId };

        var record = projection.Evolve(null, turnId, ev);

        record.ReasoningEffort.ShouldBe(AgentReasoningEffort.Medium);
    }

    [Fact]
    public void conversation_thread_preserves_reasoning_effort_on_waiting_turn()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid() };
        var turnId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        thread.Apply(new TurnWaiting(turnId, triggerId, "jules", TurnMode.Required, false, now,
            ReasoningEffort: AgentReasoningEffort.High));

        var queued = thread.Waiting.ShouldHaveSingleItem();
        queued.TurnId.ShouldBe(turnId);
        queued.ReasoningEffort.ShouldBe(AgentReasoningEffort.High);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(AgentReasoningEffort.Low, AiReasoningEffort.Low)]
    [InlineData(AgentReasoningEffort.Medium, AiReasoningEffort.Medium)]
    [InlineData(AgentReasoningEffort.High, AiReasoningEffort.High)]
    public void decide_next_maps_agent_reasoning_effort_to_ai_effort(AgentReasoningEffort? input, AiReasoningEffort? expected)
    {
        DecideNextHandler.ToAiReasoningEffort(input).ShouldBe(expected);
    }

    [Theory]
    [InlineData("o3", true)]
    [InlineData("o4-mini", true)]
    [InlineData("gpt-5", true)]
    [InlineData("gpt-5.4", true)]
    [InlineData("gemini-2.5-pro", true)]
    [InlineData("gemini-2.5-flash", true)]
    [InlineData("gemini-2.0-flash-thinking-exp", true)]
    [InlineData("deepseek-reasoner", true)]
    [InlineData("openai/o3-mini", true)]
    [InlineData("gpt-4o", false)]
    [InlineData("gpt-4o-mini", false)]
    [InlineData("gpt-4.1", false)]
    [InlineData("gpt-4-turbo", false)]
    [InlineData("gpt-4", false)]
    [InlineData("gpt-3.5-turbo", false)]
    [InlineData("openai/gpt-4o", false)]
    [InlineData("gemini-1.5-pro", false)]
    [InlineData("gemini-2.0-flash", false)]
    public void reasoning_replay_client_filters_known_non_reasoning_models_only(string model, bool expectedSupported)
    {
        ReasoningReplayChatClient.SupportsReasoningEffortParameter(model).ShouldBe(expectedSupported);

        var options = new ChatOptions { Reasoning = new ReasoningOptions { Effort = AiReasoningEffort.High } };
        var filtered = ReasoningReplayChatClient.FilterOptions(options, model);

        if (expectedSupported)
            filtered!.Reasoning!.Effort.ShouldBe(AiReasoningEffort.High);
        else
            filtered!.Reasoning.ShouldBeNull();
    }

    [Fact]
    public async Task reasoning_replay_client_strips_reasoning_for_non_reasoning_model_and_keeps_for_reasoning_model()
    {
        ChatOptions? seenNonReasoning = null;
        ChatOptions? seenReasoning = null;

        var nonReasoningInner = new CaptureOptionsClient(o => seenNonReasoning = o);
        var nonReasoningClient = new ReasoningReplayChatClient(nonReasoningInner, "gpt-4o-mini");
        await nonReasoningClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = AiReasoningEffort.High } });

        seenNonReasoning.ShouldNotBeNull();
        seenNonReasoning.Reasoning.ShouldBeNull();

        var reasoningInner = new CaptureOptionsClient(o => seenReasoning = o);
        var reasoningClient = new ReasoningReplayChatClient(reasoningInner, "o3");
        await reasoningClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = AiReasoningEffort.High } });

        seenReasoning.ShouldNotBeNull();
        seenReasoning.Reasoning.ShouldNotBeNull();
        seenReasoning.Reasoning.Effort.ShouldBe(AiReasoningEffort.High);
    }

    [Fact]
    public void anthropic_client_skips_thinking_block_on_legacy_non_thinking_claude_models()
    {
        var modern = new AnthropicChatClient("claude-sonnet-4-20250514", "sk-ant-test");
        var legacy = new AnthropicChatClient("claude-3-5-sonnet-20241022", "sk-ant-test");
        var options = new ChatOptions { Reasoning = new ReasoningOptions { Effort = AiReasoningEffort.Medium } };

        using var modernDoc = JsonDocument.Parse(modern.BuildRequestBody([new ChatMessage(ChatRole.User, "hi")], options, stream: false));
        modernDoc.RootElement.GetProperty("thinking").GetProperty("budget_tokens").GetInt32().ShouldBe(8192);

        using var legacyDoc = JsonDocument.Parse(legacy.BuildRequestBody([new ChatMessage(ChatRole.User, "hi")], options, stream: false));
        legacyDoc.RootElement.TryGetProperty("thinking", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task chatgpt_client_forwards_reasoning_effort_when_set_and_omits_when_auto()
    {
        var handler = new CaptureHttpHandler();
        var client = new ChatGptChatClient(
            "gpt-5",
            (_, _) => Task.FromResult(new ChatGptCredential("tok", "acct", Guid.NewGuid())),
            new HttpClient(handler));

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "auto")]);
        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "high")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = AiReasoningEffort.High } });

        handler.Bodies.Count.ShouldBe(2);
        using var autoDoc = JsonDocument.Parse(handler.Bodies[0]);
        autoDoc.RootElement.GetProperty("reasoning").TryGetProperty("effort", out _).ShouldBeFalse();

        using var highDoc = JsonDocument.Parse(handler.Bodies[1]);
        highDoc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString().ShouldBe("high");
    }

    private sealed class CaptureOptionsClient(Action<ChatOptions?> onCall) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            onCall(options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            onCall(options);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CaptureHttpHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var sse = string.Join("\n\n",
                """data: {"type":"response.output_text.delta","delta":"ok"}""",
                """data: {"type":"response.completed","response":{"id":"r1","status":"completed","output":[]}}""") + "\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}
