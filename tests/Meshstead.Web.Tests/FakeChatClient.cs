using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Meshstead.Agents;
using Meshstead.Providers;

namespace Meshstead.Web.Tests;

/// <summary>One scripted tool call a fake model step answers with.</summary>
public sealed record FakeCall(string CallId, string Name, string ArgumentsJson);

/// <summary>
/// One scripted model step: optional text, tool calls, token usage, a thrown error, and a finish
/// reason. Consumed one per call, in order, by a <see cref="FakeChatClient"/>.
/// </summary>
public sealed record FakeStep(
    string? Text = null,
    IReadOnlyList<FakeCall>? Calls = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? CachedInputTokens = null,
    Exception? Throw = null,
    ChatFinishReason? Finish = null,
    string? Reasoning = null);

/// <summary>Scripted model for turn tests. Records every prompt it receives.</summary>
public sealed class FakeChatClient : IChatClient
{
    private readonly Lock _lock = new();
    private readonly List<IList<ChatMessage>> _calls = [];
    private readonly List<IList<AITool>> _tools = [];
    private ChatToolMode? _lastToolMode;
    private readonly Queue<FakeStep> _script = new();
    // Every call id this fake has answered with, for OwnCallsOnly.
    private readonly HashSet<string> _made = new(StringComparer.Ordinal);
    private readonly List<(string Provider, string Model)> _created = [];
    private TaskCompletionSource? _gate;
    private (TaskCompletionSource Reached, TaskCompletionSource Release)? _midStream;
    private (int Call, TaskCompletionSource Reached, TaskCompletionSource Release)? _held;

    /// <summary>What a call refused under <see cref="OwnCallsOnly"/> throws with: DeepSeek's own words, as a live woken turn met them.</summary>
    public const string ForeignCallRefusal = "HTTP 400: The `reasoning_content` in the thinking mode must be passed back to the API.";

    /// <summary>
    /// When set, a call whose messages hold an assistant tool call this fake never answered with is refused (<see cref="ForeignCallRefusal"/>),
    /// as DeepSeek's thinking mode refused one in production (2026-11-17): the calls it made itself came back without their reasoning and were
    /// taken, across many steps and turns, and the one no model made (a gated job's job_check_1) was not. Recorded before it is refused, as a
    /// real request reaches the provider. Off by default; <see cref="Reset"/> turns it off.
    /// </summary>
    public bool OwnCallsOnly { get; set; }

    /// <summary>Reply for the n-th call (1-based). Default "ok".</summary>
    public Func<int, string> Reply { get; set; } = _ => "ok";
    /// <summary>When set, the next call streams this many chunks and then throws.</summary>
    public int? ThrowAfterChunks { get; set; }
    /// <summary>
    /// For calls that offer tools (optional turns): the n-th call's <c>send_message</c> text, or null to
    /// say nothing by calling <c>stay_quiet</c>. Unset = <c>stay_quiet</c>.
    /// </summary>
    public Func<int, string?>? SendMessage { get; set; }
    /// <summary>
    /// For calls that offer tools: the n-th call's plain-text answer, with no tool call, or null to fall
    /// through to <see cref="SendMessage"/>. Unset = no plain-text answer.
    /// </summary>
    public Func<int, string?>? PlainText { get; set; }
    /// <summary>The tools offered on each call (empty for calls without tools).</summary>
    public IReadOnlyList<IList<AITool>> OfferedTools { get { lock (_lock) return _tools.ToList(); } }
    /// <summary>The tool mode the last non-streamed call asked for.</summary>
    public ChatToolMode? LastToolMode { get { lock (_lock) return _lastToolMode; } }
    /// <summary>
    /// When set, a call blocked by <see cref="BlockNextCall"/> that is cancelled throws this instead of
    /// <see cref="OperationCanceledException"/>, as an HTTP stack aborted mid-call can.
    /// </summary>
    public Exception? CancelledThrows { get; set; }
    /// <summary>What provider "fake" says it offers; null = any name.</summary>
    public IReadOnlyList<string>? Models { get; set; }
    /// <summary>The context window provider "fake" reports for each model; a model not here reports none.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, int> ReportedWindows { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<IList<ChatMessage>> Calls { get { lock (_lock) return _calls.ToList(); } }

    /// <summary>The provider and model of each client the factory made for this fake (<see cref="FakeAwareChatClientFactory"/>), in order.</summary>
    public IReadOnlyList<(string Provider, string Model)> CreatedFor { get { lock (_lock) return _created.ToList(); } }

    /// <summary>Records a client made for <paramref name="provider"/> and <paramref name="model"/>.</summary>
    public void Created(string provider, string model) { lock (_lock) _created.Add((provider, model)); }

    /// <summary>The next call waits for <paramref name="gate"/> (honouring cancellation) before streaming.</summary>
    public void BlockNextCall(TaskCompletionSource gate) { lock (_lock) _gate = gate; }

    /// <summary>
    /// The <paramref name="call"/>-th call (1-based, counting every call since <see cref="Reset"/>, as <see cref="Calls"/> does)
    /// completes <paramref name="reached"/> once it is made, then waits for <paramref name="release"/> (honouring cancellation)
    /// before it answers. It holds a later step's call, where <see cref="BlockNextCall"/> would catch the first, and says when
    /// the call is being made, so nothing polls for it.
    /// </summary>
    public void HoldCall(int call, TaskCompletionSource reached, TaskCompletionSource release) { lock (_lock) _held = (call, reached, release); }

    /// <summary>Under the lock, just after a call is recorded: the gate it waits on (a held call's, else the next call's), and the held call's signal.</summary>
    private (TaskCompletionSource? Gate, TaskCompletionSource? Reached) TakeGate()
    {
        if (_held is { } held && held.Call == _calls.Count)
        {
            _held = null;
            return (held.Release, held.Reached);
        }
        var gate = _gate;
        _gate = null;
        return (gate, null);
    }

    /// <summary>
    /// The next streamed call yields its first chunk, completes <paramref name="reached"/>, then waits for
    /// <paramref name="release"/> (honouring cancellation) before the rest.
    /// </summary>
    public void BlockNextCallAfterFirstChunk(TaskCompletionSource reached, TaskCompletionSource release) { lock (_lock) _midStream = (reached, release); }

    /// <summary>Queues scripted steps; the next calls consume them in order, one step per call.</summary>
    public void Script(params FakeStep[] steps)
    {
        lock (_lock) foreach (var step in steps) _script.Enqueue(step);
    }

    /// <summary>
    /// Optional per-call selector invoked under the fake's lock for concurrent turns (e.g. parent + subagent).
    /// When it returns a non-null <see cref="FakeStep"/>, that step is used instead of <see cref="Script"/>.
    /// </summary>
    public Func<IList<ChatMessage>, IList<AITool>, FakeStep?>? ChooseStep { get; set; }

    /// <summary>How many scripted steps are still waiting.</summary>
    public int Scripted { get { lock (_lock) return _script.Count; } }

    /// <summary>Drops the steps still waiting, keeping the calls made.</summary>
    public void ClearScript() { lock (_lock) _script.Clear(); }

    public void Reset()
    {
        lock (_lock) { _calls.Clear(); _tools.Clear(); _lastToolMode = null; _gate = null; _midStream = null; _held = null; _script.Clear(); _made.Clear(); _created.Clear(); }
        OwnCallsOnly = false;
        ChooseStep = null;
        SendMessage = null;
        PlainText = null;
        Reply = _ => "ok";
        ThrowAfterChunks = null;
        Models = null;
        ReportedWindows.Clear();
        CancelledThrows = null;
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        TaskCompletionSource? gate = null;
        TaskCompletionSource? reached = null;
        FakeStep? step = null;
        lock (_lock)
        {
            var msgList = messages.ToList();
            var toolList = options?.Tools?.ToList() ?? [];
            var picked = ChooseStep?.Invoke(msgList, toolList);
            if (picked is not null || _script.Count > 0)
            {
                _calls.Add(msgList);
                _tools.Add(toolList);
                _lastToolMode = options?.ToolMode;
                (gate, reached) = TakeGate();
                // Refused before the step is taken, as the streamed path does: a refused request uses up no scripted step.
                Refuse(msgList);
                Made(step = picked ?? _script.Dequeue());
            }
        }

        if (step is not null)
        {
            reached?.TrySetResult();
            if (gate is not null) await WaitAsync(gate, cancellationToken);
            if (step.Throw is { } ex) throw ex;
            var contents = new List<AIContent>();
            if (step.Reasoning is { Length: > 0 }) contents.Add(new TextReasoningContent(step.Reasoning));
            if (step.Text is { Length: > 0 }) contents.Add(new TextContent(step.Text));
            contents.AddRange((step.Calls ?? []).Select(BuildCallContent));
            var response = new ChatResponse([new ChatMessage(ChatRole.Assistant, contents)])
            {
                Usage = BuildUsage(step),
                FinishReason = step.Finish
            };
            return response;
        }

        if (options?.Tools is { Count: > 0 } tools)
        {
            int call;
            int? throwAfter;
            lock (_lock)
            {
                _calls.Add(messages.ToList());
                _tools.Add(tools.ToList());
                call = _calls.Count;
                (gate, reached) = TakeGate();
                throwAfter = ThrowAfterChunks;
                ThrowAfterChunks = null;
                Refuse(messages);
                _made.Add("call-" + call);
            }
            reached?.TrySetResult();
            if (gate is not null) await WaitAsync(gate, cancellationToken);
            if (throwAfter is not null) throw new HttpRequestException("fake provider exploded");

            if (PlainText?.Invoke(call) is { } plain)
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, plain));
            var said = SendMessage?.Invoke(call);
            return said is null
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-" + call, "stay_quiet", new Dictionary<string, object?>())]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-" + call, "send_message", new Dictionary<string, object?> { ["text"] = said })]));
        }

        var text = "";
        await foreach (var u in GetStreamingResponseAsync(messages, options, cancellationToken)) text += u.Text;
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, text));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        int call;
        TaskCompletionSource? gate;
        TaskCompletionSource? reached;
        (TaskCompletionSource Reached, TaskCompletionSource Release)? midStream = null;
        int? throwAfter = null;
        FakeStep? step = null;
        lock (_lock)
        {
            var msgList = messages.ToList();
            var toolList = options?.Tools?.ToList() ?? [];
            _calls.Add(msgList);
            _tools.Add(toolList);
            call = _calls.Count;
            (gate, reached) = TakeGate();
            Refuse(msgList);
            var picked = ChooseStep?.Invoke(msgList, toolList);
            if (picked is not null) Made(step = picked);
            else if (_script.Count > 0) Made(step = _script.Dequeue());
            else
            {
                midStream = _midStream;
                _midStream = null;
                throwAfter = ThrowAfterChunks;
                ThrowAfterChunks = null;
            }
        }

        reached?.TrySetResult();
        if (gate is not null) await WaitAsync(gate, cancellationToken);

        if (step is not null)
        {
            if (step.Throw is { } ex) throw ex;

            var textChunks = step.Text is { Length: > 0 } text
                ? text.Chunk(Math.Max(1, text.Length / 3)).Select(c => new string(c)).ToList()
                : new List<string>();
            var calls = step.Calls ?? [];
            var hasUsage = step.InputTokens is not null || step.OutputTokens is not null || step.CachedInputTokens is not null;
            var reasoning = step.Reasoning is { Length: > 0 };
            var total = (reasoning ? 1 : 0) + textChunks.Count + calls.Count + (hasUsage ? 1 : 0);
            if (total == 0 && step.Finish is not null) total = 1;
            var yielded = 0;

            if (reasoning)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(step.Reasoning)]) { FinishReason = FinishFor() };
            }
            foreach (var chunk in textChunks)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, chunk) { FinishReason = FinishFor() };
            }
            foreach (var c in calls)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, new List<AIContent> { BuildCallContent(c) }) { FinishReason = FinishFor() };
            }
            if (hasUsage)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(BuildUsage(step)!)]) { FinishReason = FinishFor() };
            }
            if (!hasUsage && textChunks.Count == 0 && calls.Count == 0 && step.Finish is not null)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, "") { FinishReason = step.Finish };
            }
            yield break;

            ChatFinishReason? FinishFor() => ++yielded == total ? step.Finish : null;
        }

        var reply = Reply(call);
        var chunks = reply.Chunk(Math.Max(1, reply.Length / 3)).Select(c => new string(c)).ToList();
        for (var i = 0; i < chunks.Count; i++)
        {
            if (throwAfter is { } n && i == n) throw new HttpRequestException("fake provider exploded");
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, chunks[i]);
            if (i == 0 && midStream is { } mid)
            {
                mid.Reached.TrySetResult();
                await mid.Release.Task.WaitAsync(cancellationToken);
            }
        }
        if (throwAfter is { } m && m >= chunks.Count) throw new HttpRequestException("fake provider exploded");
    }

    /// <summary>Under the lock: under <see cref="OwnCallsOnly"/>, refuses messages that hold an assistant tool call this fake never made.</summary>
    private void Refuse(IEnumerable<ChatMessage> messages)
    {
        if (!OwnCallsOnly) return;
        var foreign = messages.Where(m => m.Role == ChatRole.Assistant).SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .FirstOrDefault(c => !_made.Contains(c.CallId));
        if (foreign is not null) throw new InvalidOperationException($"{ForeignCallRefusal} (call {foreign.CallId})");
    }

    /// <summary>Under the lock: the calls a scripted step answers with are this fake's own.</summary>
    private void Made(FakeStep step)
    {
        foreach (var c in step.Calls ?? []) _made.Add(c.CallId);
    }

    private async Task WaitAsync(TaskCompletionSource gate, CancellationToken ct)
    {
        try { await gate.Task.WaitAsync(ct); }
        catch (OperationCanceledException) when (CancelledThrows is { } instead) { throw instead; }
    }

    private static FunctionCallContent BuildCallContent(FakeCall call)
    {
        try
        {
            return new FunctionCallContent(call.CallId, call.Name, JsonSerializer.Deserialize<Dictionary<string, object?>>(call.ArgumentsJson));
        }
        catch (JsonException ex)
        {
            return new FunctionCallContent(call.CallId, call.Name, null) { Exception = ex };
        }
    }

    private static UsageDetails? BuildUsage(FakeStep step)
    {
        if (step.InputTokens is null && step.OutputTokens is null && step.CachedInputTokens is null) return null;
        return new UsageDetails
        {
            InputTokenCount = step.InputTokens,
            OutputTokenCount = step.OutputTokens,
            CachedInputTokenCount = step.CachedInputTokens
        };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }
}

/// <summary>
/// Test-only: provider "fake", and any provider named "fake-…" (so an agent's backup can be another provider), resolves to the fixture's
/// <see cref="FakeChatClient"/>, wrapped in a <see cref="ScrubbingChatClient"/> as every real client is, so the turn sees the same exceptions it
/// would see in production. Each client made is recorded (<see cref="FakeChatClient.CreatedFor"/>). Every other provider goes to the real factory.
/// </summary>
public sealed class FakeAwareChatClientFactory(IAgentChatClientFactory inner, FakeChatClient fake, DatabaseBlips? blips = null) : IAgentChatClientFactory
{
    public const string Provider = "fake";

    private static bool IsFake(string provider) => provider == Provider || provider.StartsWith(Provider + "-", StringComparison.Ordinal);

    public async Task<bool> HasProviderAsync(string provider, CancellationToken ct) =>
        IsFake(provider) || await inner.HasProviderAsync(provider, ct);

    public Task<IChatClient> CreateAsync(AgentDefinition agent, CancellationToken ct)
    {
        if (!IsFake(agent.Provider)) return inner.CreateAsync(agent, ct);
        blips?.Lookup();
        fake.Created(agent.Provider, agent.Model);
        return Task.FromResult<IChatClient>(new ScrubbingChatClient(fake, null));
    }

    public Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct) =>
        IsFake(provider) ? Task.FromResult(new ProviderModels(fake.Models)) : inner.ListModelsAsync(provider, ct);

    public Task<int?> ContextWindowAsync(string provider, string model, CancellationToken ct) =>
        IsFake(provider)
            ? Task.FromResult(fake.ReportedWindows.TryGetValue(model, out var window) ? window : (int?)null)
            : inner.ContextWindowAsync(provider, model, ct);
}
