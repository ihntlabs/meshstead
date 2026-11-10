using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Porchlight.Providers;

/// <summary>A dev provider that streams back <c>"echo: " + last user message</c>.</summary>
public sealed class EchoChatClient : IChatClient
{
    private static string Reply(IEnumerable<ChatMessage> messages) =>
        "echo: " + (messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "");

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Reply(messages))));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var reply = Reply(messages);
        var split = Math.Min(6, reply.Length);
        foreach (var chunk in new[] { reply[..split], reply[split..] })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chunk.Length == 0) continue;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
