using System.Runtime.CompilerServices;
using Google.GenAI;
using Google.GenAI.Types;
using Meshstead.Providers.ChatGpt;
using Microsoft.Extensions.AI;
using AIChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Meshstead.Providers.Gemini;

/// <summary>
/// Wraps Google's official <see cref="Google.GenAI"/> <see cref="IChatClient"/> adapter for Meshstead:
/// enforces <c>v1beta</c>, keeps trailing volatile <see cref="ChatRole.System"/> messages at the end of
/// <c>contents</c> (as <see cref="ChatRole.User"/>) so <c>systemInstruction</c> and the conversation prefix stay
/// byte-identical for implicit prompt caching, folds <c>ThoughtsTokenCount</c> into <see cref="UsageDetails.OutputTokenCount"/>
/// to match output billing, tags and repositions <c>ThoughtSignature</c> items across multi-step tool turns via
/// <see cref="ReasoningAssembly"/>, maps <see cref="ReasoningOptions.Effort"/> per Gemini generation (2.5
/// <c>ThinkingBudget</c> vs. 3+/4+ <c>ThinkingLevel</c>), and translates <see cref="ApiException"/> into
/// <see cref="ProviderException"/> so HTTP 4xx errors are not misclassified as retryable transport failures.
/// </summary>
public sealed class GeminiChatClient : DelegatingChatClient
{
    internal const string FunctionCallSignaturePrefix = "fc:";
    internal const string ThoughtSignaturePrefix = "thought:";

    private readonly string modelId;
    private readonly ChatClientMetadata metadata;

    public GeminiChatClient(string model, string apiKey, string? baseUrl = null, HttpClient? http = null)
        : this(model, GeminiEndpoint.ParseBaseUrl(baseUrl).BaseUrl, GeminiEndpoint.CreateClient(apiKey, baseUrl, http))
    {
    }

    private GeminiChatClient(string model, string parsedBaseUrl, Client sdkClient)
        : base(sdkClient.AsIChatClient(GeminiEndpoint.NormalizeModelId(model)))
    {
        modelId = GeminiEndpoint.NormalizeModelId(model);
        metadata = new ChatClientMetadata(ProviderKinds.Gemini, new Uri(parsedBaseUrl), modelId);
    }

    public override object? GetService(System.Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType == typeof(ChatClientMetadata))
            return metadata;
        return base.GetService(serviceType, serviceKey);
    }

    protected override void Dispose(bool disposing)
    {
        // SharedHttp (or caller-owned HttpClient) is reused across requests; do not dispose the underlying ApiClient.
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<AIChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var preparedMessages = PrepareMessages(messages);
        var preparedOptions = PrepareOptions(options, modelId, stripReasoning: false);
        try
        {
            var response = await base.GetResponseAsync(preparedMessages, preparedOptions, cancellationToken);
            NormalizeInboundResponse(response);
            return response;
        }
        catch (ApiException ex) when (options?.Reasoning is not null && IsUnsupportedThinkingError(ex))
        {
            var fallbackOptions = PrepareOptions(options, modelId, stripReasoning: true);
            try
            {
                var response = await base.GetResponseAsync(preparedMessages, fallbackOptions, cancellationToken);
                NormalizeInboundResponse(response);
                return response;
            }
            catch (ApiException retryEx)
            {
                throw TranslateException(retryEx);
            }
        }
        catch (ApiException ex)
        {
            throw TranslateException(ex);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<AIChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var preparedMessages = PrepareMessages(messages);
        var preparedOptions = PrepareOptions(options, modelId, stripReasoning: false);

        var retryWithoutThinking = false;
        var yielded = false;
        string? lastCallId = null;
        var thoughtIndex = 0;

        await using (var enumerator = base.GetStreamingResponseAsync(preparedMessages, preparedOptions, cancellationToken)
            .GetAsyncEnumerator(cancellationToken))
        {
            while (true)
            {
                ChatResponseUpdate update;
                try
                {
                    if (!await enumerator.MoveNextAsync()) break;
                    update = enumerator.Current;
                }
                catch (ApiException ex) when (!yielded && options?.Reasoning is not null && IsUnsupportedThinkingError(ex))
                {
                    retryWithoutThinking = true;
                    break;
                }
                catch (ApiException ex)
                {
                    throw TranslateException(ex);
                }

                yielded = true;
                NormalizeInboundContents(update.Contents, ref lastCallId, ref thoughtIndex);
                yield return update;
            }
        }

        if (retryWithoutThinking)
        {
            var fallbackOptions = PrepareOptions(options, modelId, stripReasoning: true);
            lastCallId = null;
            thoughtIndex = 0;
            await using var enumerator = base.GetStreamingResponseAsync(preparedMessages, fallbackOptions, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                ChatResponseUpdate update;
                try
                {
                    if (!await enumerator.MoveNextAsync()) break;
                    update = enumerator.Current;
                }
                catch (ApiException ex)
                {
                    throw TranslateException(ex);
                }

                NormalizeInboundContents(update.Contents, ref lastCallId, ref thoughtIndex);
                yield return update;
            }
        }
    }

    private static void NormalizeInboundResponse(ChatResponse response)
    {
        NormalizeUsage(response.Usage);
        string? lastCallId = null;
        var thoughtIndex = 0;
        foreach (var message in response.Messages)
            NormalizeInboundContents(message.Contents, ref lastCallId, ref thoughtIndex);
    }

    /// <summary>
    /// Folds Gemini's separate <see cref="UsageDetails.ReasoningTokenCount"/> (<c>ThoughtsTokenCount</c>) into
    /// <see cref="UsageDetails.OutputTokenCount"/> so billed output tokens match OpenAI/Anthropic accounting.
    /// </summary>
    internal static void NormalizeUsage(UsageDetails? usage)
    {
        if (usage?.ReasoningTokenCount is > 0 and var thoughts)
            usage.OutputTokenCount = (usage.OutputTokenCount ?? 0) + thoughts;
    }

    /// <summary>
    /// Ensures every <see cref="FunctionCallContent"/> has a non-empty <see cref="FunctionCallContent.CallId"/> and tags
    /// each <see cref="TextReasoningContent"/> carrying <c>ProtectedData</c> (<c>ThoughtSignature</c>) with a unique
    /// <see cref="ReasoningAssembly.ItemId"/> (<c>fc:&lt;callId&gt;</c> or <c>thought:&lt;n&gt;</c>) so
    /// <see cref="ReasoningAssembly"/> preserves them individually instead of coalescing them.
    /// </summary>
    internal static void NormalizeInboundContents(IList<AIContent> contents, ref string? lastCallId, ref int thoughtIndex)
    {
        for (var i = 0; i < contents.Count; i++)
        {
            switch (contents[i])
            {
                case FunctionCallContent fc:
                    if (string.IsNullOrWhiteSpace(fc.CallId))
                    {
                        fc = new FunctionCallContent($"call_{Guid.NewGuid():N}", fc.Name, fc.Arguments)
                        {
                            AdditionalProperties = fc.AdditionalProperties,
                            RawRepresentation = fc.RawRepresentation,
                            Exception = fc.Exception,
                        };
                        contents[i] = fc;
                    }
                    lastCallId = fc.CallId;
                    break;

                case TextReasoningContent r when !string.IsNullOrEmpty(r.ProtectedData):
                    r.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                    if (string.IsNullOrWhiteSpace(r.Text) && lastCallId is not null)
                    {
                        r.AdditionalProperties[ReasoningAssembly.ItemId] = FunctionCallSignaturePrefix + lastCallId;
                        lastCallId = null;
                    }
                    else
                    {
                        r.AdditionalProperties[ReasoningAssembly.ItemId] = $"{ThoughtSignaturePrefix}{thoughtIndex++}";
                    }
                    break;

                case TextReasoningContent:
                    break;

                case UsageContent uc:
                    NormalizeUsage(uc.Details);
                    break;

                default:
                    lastCallId = null;
                    break;
            }
        }
    }

    /// <summary>
    /// Demotes any <see cref="ChatRole.System"/> message appearing after non-system messages to
    /// <see cref="ChatRole.User"/> so <c>GoogleGenAIChatClient</c> does not hoist volatile trailing notes into
    /// <c>systemInstruction</c> at token 0 (busting implicit prefix caching), and repositions <c>fc:&lt;callId&gt;</c>
    /// signature items immediately after their matching <see cref="FunctionCallContent"/> so
    /// <c>GoogleGenAIChatClient</c> attaches each <c>ThoughtSignature</c> directly to its <c>FunctionCall</c> part
    /// on outbound replay.
    /// </summary>
    internal static List<AIChatMessage> PrepareMessages(IEnumerable<AIChatMessage> messages)
    {
        var result = new List<AIChatMessage>();
        var sawNonSystem = false;
        foreach (var m in messages)
        {
            if (m.Role == ChatRole.System)
            {
                if (!sawNonSystem)
                {
                    result.Add(m);
                }
                else
                {
                    result.Add(new AIChatMessage(ChatRole.User, m.Contents)
                    {
                        AuthorName = m.AuthorName,
                        MessageId = m.MessageId,
                        AdditionalProperties = m.AdditionalProperties,
                    });
                }
                continue;
            }

            sawNonSystem = true;
            if (m.Role != ChatRole.Assistant || !HasFunctionCallSignatures(m.Contents))
            {
                result.Add(m);
                continue;
            }

            var byCallId = new Dictionary<string, TextReasoningContent>(StringComparer.Ordinal);
            var remaining = new List<AIContent>(m.Contents.Count);
            foreach (var c in m.Contents)
            {
                if (c is TextReasoningContent r
                    && r.AdditionalProperties?.TryGetValue(ReasoningAssembly.ItemId, out var rawId) == true
                    && rawId is string itemId
                    && itemId.StartsWith(FunctionCallSignaturePrefix, StringComparison.Ordinal))
                {
                    var callId = itemId[FunctionCallSignaturePrefix.Length..];
                    byCallId[callId] = r;
                }
                else
                {
                    remaining.Add(c);
                }
            }

            var rebuilt = new List<AIContent>(m.Contents.Count);
            foreach (var c in remaining)
            {
                rebuilt.Add(c);
                if (c is FunctionCallContent fc && byCallId.Remove(fc.CallId, out var sig))
                {
                    rebuilt.Add(new TextReasoningContent(null)
                    {
                        ProtectedData = sig.ProtectedData,
                    });
                }
            }

            result.Add(new AIChatMessage(ChatRole.Assistant, rebuilt)
            {
                AuthorName = m.AuthorName,
                MessageId = m.MessageId,
                AdditionalProperties = m.AdditionalProperties,
            });
        }
        return result;
    }

    private static bool HasFunctionCallSignatures(IList<AIContent> contents)
    {
        foreach (var c in contents)
        {
            if (c is TextReasoningContent r
                && r.AdditionalProperties?.TryGetValue(ReasoningAssembly.ItemId, out var rawId) == true
                && rawId is string itemId
                && itemId.StartsWith(FunctionCallSignaturePrefix, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Configures <see cref="GenerateContentConfig"/> and <see cref="ChatOptions.Reasoning"/> per Gemini model generation:
    /// legacy non-thinking models strip reasoning, Gemini 2.5 maps effort to <c>ThinkingBudget</c>, and Gemini 3+/4+
    /// keeps <see cref="ChatOptions.Reasoning"/> so the SDK maps effort to <c>ThinkingLevel</c>. Always sets
    /// <c>AutomaticContinuation = false</c> so Meshstead's turn loop controls continuation and budgets.
    /// </summary>
    internal static ChatOptions PrepareOptions(ChatOptions? options, string modelId, bool stripReasoning)
    {
        var copy = options is null ? new ChatOptions() : options.Clone();
        var targetModel = GeminiEndpoint.NormalizeModelId(copy.ModelId is { Length: > 0 } m ? m : modelId).ToLowerInvariant();
        var prevFactory = copy.RawRepresentationFactory;

        if (stripReasoning || IsLegacyNonThinking(targetModel))
        {
            copy.Reasoning = null;
            copy.RawRepresentationFactory = c =>
            {
                var cfg = prevFactory?.Invoke(c) as GenerateContentConfig ?? new GenerateContentConfig();
                cfg.AutomaticContinuation ??= false;
                return cfg;
            };
            return copy;
        }

        if (IsGemini25(targetModel) && copy.Reasoning?.Effort is { } effort)
        {
            int? budget = effort switch
            {
                Microsoft.Extensions.AI.ReasoningEffort.None => targetModel.Contains("pro", StringComparison.Ordinal) ? null : 0,
                Microsoft.Extensions.AI.ReasoningEffort.Low => 1024,
                Microsoft.Extensions.AI.ReasoningEffort.Medium => 8192,
                _ => 24576,
            };
            copy.Reasoning = null;
            copy.RawRepresentationFactory = c =>
            {
                var cfg = prevFactory?.Invoke(c) as GenerateContentConfig ?? new GenerateContentConfig();
                cfg.AutomaticContinuation ??= false;
                if (budget is { } b)
                {
                    cfg.ThinkingConfig ??= new ThinkingConfig();
                    cfg.ThinkingConfig.ThinkingBudget ??= b;
                }
                return cfg;
            };
            return copy;
        }

        copy.RawRepresentationFactory = c =>
        {
            var cfg = prevFactory?.Invoke(c) as GenerateContentConfig ?? new GenerateContentConfig();
            cfg.AutomaticContinuation ??= false;
            return cfg;
        };
        return copy;
    }

    private static bool IsLegacyNonThinking(string lowerModel) =>
        lowerModel.StartsWith("gemini-1.0", StringComparison.Ordinal)
        || lowerModel.StartsWith("gemini-1.5", StringComparison.Ordinal)
        || (lowerModel.StartsWith("gemini-2.0", StringComparison.Ordinal) && !lowerModel.Contains("thinking", StringComparison.Ordinal));

    private static bool IsGemini25(string lowerModel) =>
        lowerModel.StartsWith("gemini-2.5", StringComparison.Ordinal);

    internal static bool IsUnsupportedThinkingError(ApiException e)
    {
        if (e.StatusCode is not (400 or 422)) return false;
        var msg = e.Message;
        if (string.IsNullOrEmpty(msg)) return false;
        return msg.Contains("thinking", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("thinkingLevel", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("thinkingBudget", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("thinkingConfig", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("unknown", StringComparison.OrdinalIgnoreCase);
    }

    internal static ProviderException TranslateException(ApiException apiEx)
    {
        var status = apiEx.StatusCode > 0 ? apiEx.StatusCode : (int?)null;
        var detail = status is { } s ? $"HTTP {s}: {apiEx.Message}" : apiEx.Message;
        return new ProviderException(detail, ErrorDecisions.Decide(status, detail), status, usageLimit: status == 402);
    }
}
