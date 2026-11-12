using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Meshstead.Providers;

/// <summary>
/// A dev provider. It streams back <c>"echo: " + last user message</c>. When the conversation's last message is
/// a tool result it answers <c>"echo: " + that result</c>; when the last user message ends with
/// <c>!tool &lt;name&gt; &lt;json&gt;</c> and that tool is offered, it answers with that one call. System messages
/// after the conversation (the per-turn note) are not part of it.
/// </summary>
public sealed class EchoChatClient : IChatClient
{
    private const string ToolCommand = "!tool ";

    private static ChatMessage Answer(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var all = messages as IList<ChatMessage> ?? messages.ToList();
        // The per-turn note (and a step-limit note) are system messages after the conversation: it ends where they begin.
        var end = all.Count;
        while (end > 0 && all[end - 1].Role == ChatRole.System) end--;
        var list = all.Take(end).ToList();
        if (list.Count > 0 && list[^1].Contents.OfType<FunctionResultContent>().LastOrDefault() is { } result)
            return new ChatMessage(ChatRole.Assistant, "echo: " + result.Result);

        var said = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        if (Call(said, options) is { } call) return new ChatMessage(ChatRole.Assistant, [call]);
        return new ChatMessage(ChatRole.Assistant, "echo: " + said);
    }

    /// <summary>The call a message ending with <c>!tool &lt;name&gt; &lt;json&gt;</c> asks for, when that tool is offered.</summary>
    private static FunctionCallContent? Call(string said, ChatOptions? options)
    {
        var at = said.LastIndexOf(ToolCommand, StringComparison.Ordinal);
        if (at < 0) return null;
        var rest = said[(at + ToolCommand.Length)..].Trim();
        var space = rest.IndexOf(' ');
        var name = space < 0 ? rest : rest[..space];
        var json = space < 0 ? "{}" : rest[(space + 1)..].Trim();
        if (name.Length == 0 || options?.Tools?.Any(t => t.Name == name) != true) return null;

        var id = "echo-" + Guid.NewGuid().ToString("N");
        try
        {
            return new FunctionCallContent(id, name, JsonSerializer.Deserialize<Dictionary<string, object?>>(json));
        }
        catch (JsonException e)
        {
            return new FunctionCallContent(id, name, null) { Exception = e };
        }
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(Answer(messages, options)));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var answer = Answer(messages, options);
        if (answer.Contents.OfType<FunctionCallContent>().Any())
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, answer.Contents) { FinishReason = ChatFinishReason.ToolCalls };
            yield break;
        }

        var reply = answer.Text;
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
