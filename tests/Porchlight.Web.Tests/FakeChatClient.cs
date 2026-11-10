using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Porchlight.Agents;
using Porchlight.Providers;

namespace Porchlight.Web.Tests;

/// <summary>Scripted model for turn tests. Records every prompt it receives.</summary>
public sealed class FakeChatClient : IChatClient
{
    private readonly Lock _lock = new();
    private readonly List<IList<ChatMessage>> _calls = [];
    private readonly List<IList<AITool>> _tools = [];
    private TaskCompletionSource? _gate;
    private (TaskCompletionSource Reached, TaskCompletionSource Release)? _midStream;

    /// <summary>Reply for the n-th call (1-based). Default "ok".</summary>
    public Func<int, string> Reply { get; set; } = _ => "ok";
    /// <summary>When set, the next call streams this many chunks and then throws.</summary>
    public int? ThrowAfterChunks { get; set; }
    /// <summary>
    /// For calls that offer tools (optional turns): the n-th call's <c>send_message</c> text, or null
    /// to answer with plain text and no tool call. Unset = plain text.
    /// </summary>
    public Func<int, string?>? SendMessage { get; set; }
    /// <summary>The tools offered on each call (empty for calls without tools).</summary>
    public IReadOnlyList<IList<AITool>> OfferedTools { get { lock (_lock) return _tools.ToList(); } }
    /// <summary>What provider "fake" says it offers; null = any name.</summary>
    public IReadOnlyList<string>? Models { get; set; }

    public IReadOnlyList<IList<ChatMessage>> Calls { get { lock (_lock) return _calls.ToList(); } }

    /// <summary>The next call waits for <paramref name="gate"/> (honouring cancellation) before streaming.</summary>
    public void BlockNextCall(TaskCompletionSource gate) { lock (_lock) _gate = gate; }

    /// <summary>
    /// The next streamed call yields its first chunk, completes <paramref name="reached"/>, then waits for
    /// <paramref name="release"/> (honouring cancellation) before the rest.
    /// </summary>
    public void BlockNextCallAfterFirstChunk(TaskCompletionSource reached, TaskCompletionSource release) { lock (_lock) _midStream = (reached, release); }

    public void Reset()
    {
        lock (_lock) { _calls.Clear(); _tools.Clear(); _gate = null; _midStream = null; }
        SendMessage = null;
        Reply = _ => "ok";
        ThrowAfterChunks = null;
        Models = null;
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Tools is { Count: > 0 } tools)
        {
            int call;
            TaskCompletionSource? gate;
            int? throwAfter;
            lock (_lock)
            {
                _calls.Add(messages.ToList());
                _tools.Add(tools.ToList());
                call = _calls.Count;
                gate = _gate;
                _gate = null;
                throwAfter = ThrowAfterChunks;
                ThrowAfterChunks = null;
            }
            if (gate is not null) await gate.Task.WaitAsync(cancellationToken);
            if (throwAfter is not null) throw new HttpRequestException("fake provider exploded");

            var said = SendMessage?.Invoke(call);
            return said is null
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, "thinking out loud"))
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
        (TaskCompletionSource Reached, TaskCompletionSource Release)? midStream;
        int? throwAfter;
        lock (_lock)
        {
            _calls.Add(messages.ToList());
            _tools.Add([]);
            call = _calls.Count;
            gate = _gate;
            _gate = null;
            midStream = _midStream;
            _midStream = null;
            throwAfter = ThrowAfterChunks;
            ThrowAfterChunks = null;
        }

        if (gate is not null) await gate.Task.WaitAsync(cancellationToken);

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

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }
}

/// <summary>Test-only: provider "fake" resolves to the fixture's <see cref="FakeChatClient"/>.</summary>
public sealed class FakeAwareChatClientFactory(IAgentChatClientFactory inner, FakeChatClient fake) : IAgentChatClientFactory
{
    public const string Provider = "fake";
    public bool HasProvider(string provider) => provider == Provider || inner.HasProvider(provider);
    public IChatClient Create(AgentDefinition agent) => agent.Provider == Provider ? fake : inner.Create(agent);
    public Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct) =>
        provider == Provider ? Task.FromResult(new ProviderModels(fake.Models)) : inner.ListModelsAsync(provider, ct);
}
