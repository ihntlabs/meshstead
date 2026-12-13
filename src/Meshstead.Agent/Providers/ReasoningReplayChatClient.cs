using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using AIChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Meshstead.Providers;

/// <summary>
/// Sends a step's reasoning back to the provider as <c>reasoning_content</c> on its assistant message, as DeepSeek's thinking mode asks
/// of a request that carries tools, and strips <see cref="ChatOptions.Reasoning"/> when targeting legacy OpenAI models known to reject
/// <c>reasoning_effort</c>. Microsoft.Extensions.AI reads <c>reasoning_content</c> from a response but does not write it, so an assistant
/// message holding a <see cref="TextReasoningContent"/> is sent as an OpenAI message built from its text and calls, with the field
/// patched on. Every other message is left as it is, so a provider that gave no reasoning never sees the field. It sits innermost: what
/// it reads has already been scrubbed of held secrets.
/// </summary>
public sealed class ReasoningReplayChatClient(IChatClient inner, string? model = null) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<AIChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(Replay(messages), FilterOptions(options, model), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<AIChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(Replay(messages), FilterOptions(options, model), cancellationToken);

    /// <summary>
    /// Returns false for well-known legacy non-reasoning models that reject <c>reasoning_effort</c> with HTTP 400
    /// (such as <c>gpt-3.5-*</c>, <c>gpt-4</c>, <c>gpt-4-turbo*</c>, <c>gpt-4o*</c>, <c>gpt-4.1*</c>, and <c>gemini-1.5*</c>/<c>gemini-2.0*</c>).
    /// Defaults to true for modern/unknown models so new reasoning models (o3/o4/gpt-5/gemini-2.5+/deepseek/qwen/etc.) work out of the box.
    /// </summary>
    public static bool SupportsReasoningEffortParameter(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return true;
        var m = modelId.Trim();
        // Strip provider prefix (e.g. "openai/gpt-4o" on OpenRouter).
        var slash = m.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < m.Length) m = m[(slash + 1)..];
        var lower = m.ToLowerInvariant();
        if (lower.StartsWith("gpt-3.5", StringComparison.Ordinal)) return false;
        if (lower == "gpt-4"
            || lower.StartsWith("gpt-4-", StringComparison.Ordinal)
            || lower.StartsWith("gpt-4o", StringComparison.Ordinal)
            || lower.StartsWith("gpt-4.1", StringComparison.Ordinal))
            return false;
        if (lower.StartsWith("gemini-1.5", StringComparison.Ordinal)
            || lower.StartsWith("gemini-1.0", StringComparison.Ordinal)
            || (lower.StartsWith("gemini-2.0", StringComparison.Ordinal) && !lower.Contains("thinking", StringComparison.Ordinal)))
            return false;
        return true;
    }

    internal static ChatOptions? FilterOptions(ChatOptions? options, string? modelId)
    {
        if (options?.Reasoning is null) return options;
        var targetModel = options.ModelId is { Length: > 0 } m ? m : modelId;
        if (SupportsReasoningEffortParameter(targetModel)) return options;
        var copy = options.Clone();
        copy.Reasoning = null;
        return copy;
    }

    private static List<AIChatMessage> Replay(IEnumerable<AIChatMessage> messages) => [.. messages.Select(m =>
        m.Role == ChatRole.Assistant && m.RawRepresentation is null && Reasoning(m) is { } reasoning ? WithReasoning(m, reasoning) : m)];

    private static string? Reasoning(AIChatMessage m)
    {
        // Encrypted reasoning belongs to the account that produced it: never replayed as another provider's plain reasoning.
        var text = string.Concat(m.Contents.OfType<TextReasoningContent>().Where(r => r.ProtectedData is null).Select(r => r.Text));
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static AIChatMessage WithReasoning(AIChatMessage m, string reasoning)
    {
        var calls = m.Contents.OfType<FunctionCallContent>()
            .Select(c => ChatToolCall.CreateFunctionToolCall(c.CallId, c.Name, BinaryData.FromString(JsonSerializer.Serialize(c.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions))))
            .ToList();
        var text = string.Concat(m.Contents.OfType<TextContent>().Select(t => t.Text));
        var raw = calls.Count > 0 ? new AssistantChatMessage(calls) : new AssistantChatMessage(text);
        if (calls.Count > 0 && text.Length > 0) raw.Content.Add(ChatMessageContentPart.CreateTextPart(text));
#pragma warning disable SCME0001 // JsonPatch is marked experimental; it is how the SDK carries a field it has no property for.
        raw.Patch.Set("$.reasoning_content"u8, reasoning);
#pragma warning restore SCME0001
        return new AIChatMessage(ChatRole.Assistant, m.Contents) { RawRepresentation = raw, AuthorName = m.AuthorName, MessageId = m.MessageId };
    }
}
