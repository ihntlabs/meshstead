using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using AIChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Meshstead.Providers;

/// <summary>
/// Sends a step's reasoning back to the provider as <c>reasoning_content</c> on its assistant message, as DeepSeek's thinking mode asks
/// of a request that carries tools, and protects non-reasoning OpenAI-compatible models from <c>reasoning_effort</c> rejections via a
/// static exclusion filter plus a 1-shot retry without <see cref="ChatOptions.Reasoning"/> on HTTP 400/422 unsupported-parameter errors.
/// Microsoft.Extensions.AI reads <c>reasoning_content</c> from a response but does not write it, so an assistant
/// message holding a <see cref="TextReasoningContent"/> is sent as an OpenAI message built from its text and calls, with the field
/// patched on. Every other message is left as it is, so a provider that gave no reasoning never sees the field. It sits innermost: what
/// it reads has already been scrubbed of held secrets.
/// </summary>
public sealed class ReasoningReplayChatClient(IChatClient inner, string? model = null) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<AIChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var replayed = Replay(messages);
        var filtered = FilterOptions(options, model);
        try
        {
            return await base.GetResponseAsync(replayed, filtered, cancellationToken);
        }
        catch (Exception e) when (filtered?.Reasoning is not null && IsUnsupportedReasoningError(e))
        {
            return await base.GetResponseAsync(replayed, WithoutReasoning(filtered), cancellationToken);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<AIChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var replayed = Replay(messages);
        var filtered = FilterOptions(options, model);

        var retryWithoutReasoning = false;
        var yielded = false;
        await using (var enumerator = base.GetStreamingResponseAsync(replayed, filtered, cancellationToken).GetAsyncEnumerator(cancellationToken))
        {
            while (true)
            {
                ChatResponseUpdate update;
                try
                {
                    if (!await enumerator.MoveNextAsync()) break;
                    update = enumerator.Current;
                }
                catch (Exception e) when (!yielded && filtered?.Reasoning is not null && IsUnsupportedReasoningError(e))
                {
                    retryWithoutReasoning = true;
                    break;
                }

                yielded = true;
                yield return update;
            }
        }

        if (retryWithoutReasoning)
        {
            await foreach (var update in base.GetStreamingResponseAsync(replayed, WithoutReasoning(filtered!), cancellationToken))
                yield return update;
        }
    }

    /// <summary>
    /// Returns false for well-known non-reasoning model families that reject <c>reasoning_effort</c> with HTTP 400/422
    /// (such as legacy OpenAI <c>gpt-3.5*</c>/<c>gpt-4*</c>, <c>gemini-1.x</c>/<c>gemini-2.0*</c> non-thinking,
    /// <c>deepseek-chat</c>, <c>mistral-*</c>/<c>codestral*</c>/<c>ministral*</c>/<c>pixtral*</c>, and <c>llama-*</c>/<c>meta-llama*</c>).
    /// Defaults to true for reasoning/unknown models (o3/o4/gpt-5/gemini-2.5+/deepseek-reasoner/qwen3/etc.), backed by a
    /// 1-shot retry without <c>Reasoning</c> if an unknown endpoint still rejects the parameter.
    /// </summary>
    public static bool SupportsReasoningEffortParameter(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return true;
        var m = modelId.Trim();
        // Strip provider prefix (e.g. "openai/gpt-4o" or "meta-llama/llama-3.3-70b" on OpenRouter).
        var slash = m.LastIndexOf('/');
        var fullLower = m.ToLowerInvariant();
        if (fullLower.StartsWith("meta-llama/", StringComparison.Ordinal)) return false;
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
        if (lower == "deepseek-chat" || lower.StartsWith("deepseek-chat-", StringComparison.Ordinal))
            return false;
        if (lower.StartsWith("mistral-", StringComparison.Ordinal)
            || lower.StartsWith("codestral", StringComparison.Ordinal)
            || lower.StartsWith("ministral", StringComparison.Ordinal)
            || lower.StartsWith("pixtral", StringComparison.Ordinal))
            return false;
        if (lower.StartsWith("llama-", StringComparison.Ordinal)
            || lower.StartsWith("llama3", StringComparison.Ordinal)
            || lower.StartsWith("llama2", StringComparison.Ordinal)
            || lower.StartsWith("meta-llama", StringComparison.Ordinal))
            return false;
        return true;
    }

    internal static ChatOptions? FilterOptions(ChatOptions? options, string? modelId)
    {
        if (options?.Reasoning is null) return options;
        var targetModel = options.ModelId is { Length: > 0 } m ? m : modelId;
        return SupportsReasoningEffortParameter(targetModel) ? options : WithoutReasoning(options);
    }

    private static ChatOptions WithoutReasoning(ChatOptions options)
    {
        var copy = options.Clone();
        copy.Reasoning = null;
        return copy;
    }

    internal static bool IsUnsupportedReasoningError(Exception e)
    {
        int? status = e switch
        {
            ClientResultException cre => cre.Status,
            ProviderException pe => pe.Status,
            _ => null,
        };
        if (status is not (400 or 422)) return false;

        var msg = e.Message;
        if (string.IsNullOrEmpty(msg)) return false;
        return msg.Contains("reasoning", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("extra inputs", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("unknown", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("unsupported", StringComparison.OrdinalIgnoreCase);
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
