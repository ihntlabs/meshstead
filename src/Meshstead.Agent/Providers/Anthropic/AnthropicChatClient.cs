using System.Buffers;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Meshstead.Providers.ChatGpt;
using Meshstead.Rooms;
using Microsoft.Extensions.AI;

namespace Meshstead.Providers.Anthropic;

/// <summary>
/// Native Anthropic Messages API (<c>POST /v1/messages</c>) client implementing <see cref="IChatClient"/>
/// with raw <see cref="HttpClient"/> + <see cref="System.Text.Json"/>, streaming and non-streaming support,
/// extended <c>thinking</c> / <c>redacted_thinking</c> blocks, and 4-breakpoint prompt caching
/// (<c>cache_control: {"type": "ephemeral"}</c>).
/// </summary>
public sealed class AnthropicChatClient(string model, string apiKey, string? baseUrl = null, HttpClient? http = null) : IChatClient
{
    private const string RedactedThinkingKey = "anthropicRedactedThinking";
    private const string ExtendedCacheTtlBeta = "extended-cache-ttl-2025-04-11";
    private const int DefaultThinkingBudgetTokens = 8192;
    private const int MinThinkingBudgetTokens = 1024;
    private static readonly HttpClient SharedHttp = new();

    private readonly Uri messagesUri = AnthropicEndpoint.MessagesUri(baseUrl);
    private readonly bool isDefaultEndpoint = PromptCachePolicy.IsDefaultAnthropicEndpoint(baseUrl);
    private readonly ChatClientMetadata metadata = new("anthropic", AnthropicEndpoint.BaseUri(baseUrl), model);

    private HttpClient Http => http ?? SharedHttp;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var (body, usesExtendedTtl) = BuildRequestBodyWithMeta(messages, options, stream: false);
        using var request = CreateRequest(body, usesExtendedTtl);
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException and not ProviderException)
        {
            throw TransportFailure(e);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await HttpFailureAsync(response, cancellationToken);

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParseNonStreamingResponse(json);
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (body, usesExtendedTtl) = BuildRequestBodyWithMeta(messages, options, stream: true);
        using var request = CreateRequest(body, usesExtendedTtl);
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException and not ProviderException)
        {
            throw TransportFailure(e);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await HttpFailureAsync(response, cancellationToken);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            await foreach (var update in ReadSseStreamAsync(reader, cancellationToken))
                yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is not null) return null;
        if (serviceType == typeof(ChatClientMetadata)) return metadata;
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose() { }

    private HttpRequestMessage CreateRequest(byte[] utf8Json, bool usesExtendedTtl = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, messagesUri)
        {
            Content = new ByteArrayContent(utf8Json),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Add("anthropic-version", AnthropicEndpoint.ApiVersion);
        if (usesExtendedTtl)
            request.Headers.Add("anthropic-beta", ExtendedCacheTtlBeta);
        return request;
    }

    private async IAsyncEnumerable<ChatResponseUpdate> ReadSseStreamAsync(StreamReader reader,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var state = new StreamState(model);
        string? currentEvent = null;
        var dataLines = new StringBuilder();

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException and not ProviderException)
            {
                throw TransportFailure(e);
            }

            if (line is null)
            {
                if (dataLines.Length > 0)
                {
                    foreach (var update in HandleSseEvent(currentEvent, dataLines.ToString(), state))
                        yield return update;
                }
                break;
            }

            if (line.Length == 0)
            {
                if (dataLines.Length > 0)
                {
                    var payload = dataLines.ToString();
                    dataLines.Clear();
                    var evt = currentEvent;
                    currentEvent = null;
                    foreach (var update in HandleSseEvent(evt, payload, state))
                        yield return update;
                }
                else
                {
                    currentEvent = null;
                }
                continue;
            }

            if (line.StartsWith(':')) continue;

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (dataLines.Length > 0) dataLines.Append('\n');
                dataLines.Append(line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..]);
            }
        }

        if (!state.UsageEmitted && state.Usage.ToUsageDetails() is { } remainingUsage)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(remainingUsage)])
            {
                ResponseId = state.MessageId,
                ModelId = state.ResponseModel,
            };
        }
    }

    private IEnumerable<ChatResponseUpdate> HandleSseEvent(string? eventName, string payload, StreamState state)
    {
        if (payload == "[DONE]") yield break;

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var type = Text(root, "type") ?? eventName;

        switch (type)
        {
            case "ping":
                yield break;

            case "error":
                throw StreamError(root);

            case "message_start":
                if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                {
                    state.MessageId = Text(msg, "id") ?? state.MessageId;
                    state.ResponseModel = Text(msg, "model") ?? state.ResponseModel;
                    if (msg.TryGetProperty("usage", out var startUsage))
                        state.Usage.Merge(startUsage);
                }
                yield break;

            case "content_block_start":
                if (root.TryGetProperty("index", out var startIdxEl) && startIdxEl.TryGetInt32(out var startIdx)
                    && root.TryGetProperty("content_block", out var blockEl) && blockEl.ValueKind == JsonValueKind.Object)
                {
                    var blockType = Text(blockEl, "type");
                    switch (blockType)
                    {
                        case "text":
                            state.Blocks[startIdx] = new StreamingBlock(BlockKind.Text);
                            if (Text(blockEl, "text") is { Length: > 0 } initialText)
                                yield return Update(state.MessageId, state.ResponseModel, new TextContent(initialText));
                            break;

                        case "thinking":
                            var itemId = $"thinking_{startIdx}";
                            var thinkingBlock = new StreamingBlock(BlockKind.Thinking) { ItemId = itemId };
                            if (Text(blockEl, "signature") is { Length: > 0 } initialSig)
                                thinkingBlock.Signature.Append(initialSig);
                            state.Blocks[startIdx] = thinkingBlock;
                            if (Text(blockEl, "thinking") is { Length: > 0 } initialThinking)
                                yield return Update(state.MessageId, state.ResponseModel, ReasoningContent(initialThinking, null, itemId, redacted: false));
                            break;

                        case "redacted_thinking":
                            state.Blocks[startIdx] = new StreamingBlock(BlockKind.RedactedThinking);
                            if (Text(blockEl, "data") is { Length: > 0 } redactedData)
                                yield return Update(state.MessageId, state.ResponseModel, ReasoningContent("", redactedData, $"thinking_{startIdx}", redacted: true));
                            break;

                        case "tool_use":
                            var toolBlock = new StreamingBlock(BlockKind.ToolUse)
                            {
                                ToolCallId = Text(blockEl, "id") ?? $"toolu_{startIdx}",
                                ToolName = Text(blockEl, "name") ?? "",
                            };
                            if (blockEl.TryGetProperty("input", out var inputEl) && inputEl.ValueKind == JsonValueKind.Object
                                && inputEl.EnumerateObject().Any())
                            {
                                toolBlock.InitialInput = inputEl.GetRawText();
                            }
                            state.Blocks[startIdx] = toolBlock;
                            break;
                    }
                }
                yield break;

            case "content_block_delta":
                if (root.TryGetProperty("index", out var deltaIdxEl) && deltaIdxEl.TryGetInt32(out var deltaIdx)
                    && root.TryGetProperty("delta", out var deltaEl) && deltaEl.ValueKind == JsonValueKind.Object)
                {
                    var deltaType = Text(deltaEl, "type");
                    state.Blocks.TryGetValue(deltaIdx, out var active);
                    switch (deltaType)
                    {
                        case "text_delta":
                            if (Text(deltaEl, "text") is { Length: > 0 } textDelta)
                                yield return Update(state.MessageId, state.ResponseModel, new TextContent(textDelta));
                            break;

                        case "thinking_delta":
                            if (Text(deltaEl, "thinking") is { Length: > 0 } thinkingDelta)
                            {
                                var itemId = active?.ItemId ?? $"thinking_{deltaIdx}";
                                yield return Update(state.MessageId, state.ResponseModel, ReasoningContent(thinkingDelta, null, itemId, redacted: false));
                            }
                            break;

                        case "signature_delta":
                            if (active is not null && Text(deltaEl, "signature") is { Length: > 0 } sigDelta)
                                active.Signature.Append(sigDelta);
                            break;

                        case "input_json_delta":
                            if (active is not null && Text(deltaEl, "partial_json") is { Length: > 0 } jsonDelta)
                                active.Json.Append(jsonDelta);
                            break;
                    }
                }
                yield break;

            case "content_block_stop":
                if (root.TryGetProperty("index", out var stopIdxEl) && stopIdxEl.TryGetInt32(out var stopIdx)
                    && state.Blocks.Remove(stopIdx, out var finished))
                {
                    if (finished.Kind == BlockKind.Thinking && finished.Signature.Length > 0)
                    {
                        yield return Update(state.MessageId, state.ResponseModel,
                            ReasoningContent("", finished.Signature.ToString(), finished.ItemId, redacted: false));
                    }
                    else if (finished.Kind == BlockKind.ToolUse)
                    {
                        var rawJson = finished.Json.Length > 0 ? finished.Json.ToString() : finished.InitialInput ?? "{}";
                        yield return Update(state.MessageId, state.ResponseModel, BuildFunctionCall(finished.ToolCallId ?? "", finished.ToolName ?? "", rawJson));
                    }
                }
                yield break;

            case "message_delta":
                ChatFinishReason? finishReason = null;
                if (root.TryGetProperty("delta", out var msgDelta) && msgDelta.ValueKind == JsonValueKind.Object)
                    finishReason = MapStopReason(Text(msgDelta, "stop_reason"));
                if (root.TryGetProperty("usage", out var deltaUsage))
                    state.Usage.Merge(deltaUsage);

                var details = state.Usage.ToUsageDetails();
                var contents = details is not null ? new List<AIContent> { new UsageContent(details) } : new List<AIContent>();
                if (details is not null) state.UsageEmitted = true;
                yield return new ChatResponseUpdate(ChatRole.Assistant, contents)
                {
                    FinishReason = finishReason,
                    ResponseId = state.MessageId,
                    ModelId = state.ResponseModel,
                };
                yield break;

            case "message_stop":
                if (!state.UsageEmitted && state.Usage.ToUsageDetails() is { } finalUsage)
                {
                    state.UsageEmitted = true;
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(finalUsage)])
                    {
                        ResponseId = state.MessageId,
                        ModelId = state.ResponseModel,
                    };
                }
                yield break;
        }
    }

    private ChatResponse ParseNonStreamingResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (Text(root, "type") == "error")
            throw StreamError(root);

        var id = Text(root, "id");
        var respModel = Text(root, "model") ?? model;
        var finishReason = MapStopReason(Text(root, "stop_reason"));

        var contents = new List<AIContent>();
        if (root.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var block in contentArr.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                switch (Text(block, "type"))
                {
                    case "text":
                        if (Text(block, "text") is { } text)
                            contents.Add(new TextContent(text));
                        break;

                    case "thinking":
                        var thinking = Text(block, "thinking") ?? "";
                        var sig = Text(block, "signature");
                        contents.Add(ReasoningContent(thinking, sig, $"thinking_{index}", redacted: false));
                        break;

                    case "redacted_thinking":
                        var data = Text(block, "data") ?? "";
                        contents.Add(ReasoningContent("", data, $"thinking_{index}", redacted: true));
                        break;

                    case "tool_use":
                        var callId = Text(block, "id") ?? $"toolu_{index}";
                        var name = Text(block, "name") ?? "";
                        var inputRaw = block.TryGetProperty("input", out var inputEl) ? inputEl.GetRawText() : "{}";
                        contents.Add(BuildFunctionCall(callId, name, inputRaw));
                        break;
                }
                index++;
            }
        }

        UsageDetails? details = null;
        if (root.TryGetProperty("usage", out var usageEl))
        {
            var acc = new UsageAccumulator();
            acc.Merge(usageEl);
            details = acc.ToUsageDetails();
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ResponseId = id,
            ModelId = respModel,
            FinishReason = finishReason,
            Usage = details,
        };
    }

    private static ChatResponseUpdate Update(string? messageId, string? responseModel, AIContent content) =>
        new(ChatRole.Assistant, [content]) { ResponseId = messageId, ModelId = responseModel };

    private static TextReasoningContent ReasoningContent(string text, string? protectedData, string? itemId, bool redacted)
    {
        AdditionalPropertiesDictionary? props = null;
        if (itemId is not null || redacted)
        {
            props = new AdditionalPropertiesDictionary();
            if (itemId is not null) props[ReasoningAssembly.ItemId] = itemId;
            if (redacted) props[RedactedThinkingKey] = true;
        }
        return new TextReasoningContent(text)
        {
            ProtectedData = protectedData,
            AdditionalProperties = props,
        };
    }

    private static FunctionCallContent BuildFunctionCall(string callId, string name, string rawJson)
    {
        try
        {
            var args = string.IsNullOrWhiteSpace(rawJson)
                ? new Dictionary<string, object?>()
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(rawJson, AIJsonUtilities.DefaultOptions)
                  ?? new Dictionary<string, object?>();
            return new FunctionCallContent(callId, name, args);
        }
        catch (JsonException ex)
        {
            return new FunctionCallContent(callId, name, new Dictionary<string, object?>()) { Exception = ex };
        }
    }

    private static ChatFinishReason? MapStopReason(string? stopReason) => stopReason switch
    {
        null or "" => null,
        "end_turn" or "stop_sequence" or "pause_turn" => ChatFinishReason.Stop,
        "max_tokens" => ChatFinishReason.Length,
        "tool_use" => ChatFinishReason.ToolCalls,
        "refusal" => ChatFinishReason.ContentFilter,
        _ => new ChatFinishReason(stopReason),
    };

    private async Task<ProviderException> HttpFailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var body = "";
        try
        {
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Fall back to status-only message.
        }

        var (errorType, errorMessage) = ParseErrorPayload(body);
        var described = !string.IsNullOrWhiteSpace(errorMessage)
            ? $"HTTP {status}: {errorMessage}"
            : $"HTTP {status}: {response.ReasonPhrase ?? "Anthropic request failed."}";
        var decision = DecideError(status, errorType, described);
        var retryAfter = RetryAfterParser.Parse(response, DateTimeOffset.UtcNow);
        return new ProviderException(Scrub(described), decision, status, retryAfter: retryAfter);
    }

    private ProviderException StreamError(JsonElement root)
    {
        var errorObj = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
        var errorType = Text(errorObj, "type");
        var message = Text(errorObj, "message") ?? "Anthropic stream failed.";
        var described = string.IsNullOrEmpty(errorType) ? message : $"{errorType}: {message}";
        var decision = DecideError(null, errorType, described);
        return new ProviderException(Scrub(described), decision, null);
    }

    private ProviderException TransportFailure(Exception e) =>
        new(Scrub(ProviderErrors.Describe(e)), ErrorDecisions.Decide(e), null);

    private static ErrorDecision DecideError(int? status, string? errorType, string message)
    {
        var baseDecision = ErrorDecisions.Decide(status, message);
        if (baseDecision != ErrorDecision.Fail) return baseDecision;
        return errorType switch
        {
            "overloaded_error" or "rate_limit_error" or "api_error" => ErrorDecision.Retry,
            _ => ErrorDecision.Fail,
        };
    }

    private static (string? Type, string? Message) ParseErrorPayload(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return (null, err.GetString());
                if (err.ValueKind == JsonValueKind.Object) return (Text(err, "type"), Text(err, "message"));
            }
            return (Text(root, "type"), Text(root, "message"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private string Scrub(string text) => ProviderErrors.Scrub(text, apiKey);

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // ---- Request serialization + 4-breakpoint prompt caching ----

    internal byte[] BuildRequestBody(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream) =>
        BuildRequestBodyWithMeta(messages, options, stream).Body;

    private (byte[] Body, bool UsesExtendedTtl) BuildRequestBodyWithMeta(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var (systemTtl, messageTtl, usesExtendedTtl) = ResolveTtlPair(options);
        var systemBlocks = new List<string>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions))
            systemBlocks.Add(options.Instructions);

        var prepared = new List<PreparedMessage>();
        var sawNonSystem = false;

        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.System && !sawNonSystem)
            {
                foreach (var text in ExtractSystemTexts(msg))
                    systemBlocks.Add(text);
                continue;
            }

            sawNonSystem = true;
            var role = msg.Role == ChatRole.Assistant ? "assistant" : "user";
            var isTrailingSystem = msg.Role == ChatRole.System;
            var blocks = ConvertContents(msg, isTrailingSystem);
            if (blocks.Count == 0) continue;

            if (prepared.Count > 0 && prepared[^1].Role == role)
                prepared[^1].Blocks.AddRange(blocks);
            else
                prepared.Add(new PreparedMessage(role, blocks));
        }

        var effectiveModel = options?.ModelId is { Length: > 0 } m ? m : model;
        var tools = ExtractTools(options);
        var thinkingBudget = ResolveThinkingBudget(options, effectiveModel);
        var maxTokens = ResolveMaxTokens(options, thinkingBudget);

        // Compute up to 4 cache_control breakpoints:
        // 1. Last system block
        // 2. Last tool definition
        // 3. Earlier conversation history prefix
        // 4. Latest stable turn/block (excluding volatile trailing system notes and thinking blocks)
        var remaining = 4;
        int? systemCacheIndex = null;
        if (systemBlocks.Count > 0 && remaining > 0)
        {
            systemCacheIndex = systemBlocks.Count - 1;
            remaining--;
        }

        int? toolCacheIndex = null;
        if (tools.Count > 0 && remaining > 0)
        {
            toolCacheIndex = tools.Count - 1;
            remaining--;
        }

        var messageBreakpoints = SelectMessageBreakpoints(prepared, remaining);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", effectiveModel);
            writer.WriteNumber("max_tokens", maxTokens);
            writer.WriteBoolean("stream", stream);

            if (thinkingBudget is { } budget)
            {
                writer.WriteStartObject("thinking");
                writer.WriteString("type", "enabled");
                writer.WriteNumber("budget_tokens", budget);
                writer.WriteEndObject();
            }
            else
            {
                if (options?.Temperature is { } temp) writer.WriteNumber("temperature", temp);
                if (options?.TopP is { } topP) writer.WriteNumber("top_p", topP);
            }

            if (options?.StopSequences is { Count: > 0 } stops)
            {
                writer.WriteStartArray("stop_sequences");
                foreach (var s in stops)
                    if (!string.IsNullOrEmpty(s)) writer.WriteStringValue(s);
                writer.WriteEndArray();
            }

            if (systemBlocks.Count > 0)
            {
                writer.WriteStartArray("system");
                for (var i = 0; i < systemBlocks.Count; i++)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", systemBlocks[i]);
                    if (systemCacheIndex == i) WriteEphemeralCacheControl(writer, systemTtl);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            if (tools.Count > 0)
            {
                writer.WriteStartArray("tools");
                for (var i = 0; i < tools.Count; i++)
                {
                    var tool = tools[i];
                    writer.WriteStartObject();
                    writer.WriteString("name", tool.Name);
                    if (!string.IsNullOrEmpty(tool.Description))
                        writer.WriteString("description", tool.Description);
                    writer.WritePropertyName("input_schema");
                    if (tool.JsonSchema.ValueKind == JsonValueKind.Object)
                        tool.JsonSchema.WriteTo(writer);
                    else
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "object");
                        writer.WriteStartObject("properties");
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                    if (toolCacheIndex == i) WriteEphemeralCacheControl(writer, systemTtl);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                WriteToolChoice(writer, options);
            }

            writer.WriteStartArray("messages");
            for (var mIdx = 0; mIdx < prepared.Count; mIdx++)
            {
                var msg = prepared[mIdx];
                writer.WriteStartObject();
                writer.WriteString("role", msg.Role);
                writer.WriteStartArray("content");
                for (var bIdx = 0; bIdx < msg.Blocks.Count; bIdx++)
                    WriteBlock(writer, msg.Blocks[bIdx], cache: messageBreakpoints.Contains((mIdx, bIdx)), messageTtl);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return (buffer.WrittenMemory.ToArray(), usesExtendedTtl);
    }

    private (string SystemTtl, string MessageTtl, bool UsesExtendedTtl) ResolveTtlPair(ChatOptions? options)
    {
        if (!isDefaultEndpoint)
            return (PromptCacheHints.ShortTtlWire, PromptCacheHints.ShortTtlWire, false);

        var messageTtl = TryReadTtlWire(options?.AdditionalProperties, PromptCacheHints.TtlProperty) ?? PromptCacheHints.ShortTtlWire;
        var systemTtl = TryReadTtlWire(options?.AdditionalProperties, PromptCacheHints.SystemTtlProperty) ?? messageTtl;

        // Anthropic requires longer-TTL breakpoints to precede shorter-TTL ones (tools -> system -> messages).
        if (messageTtl == PromptCacheHints.ExtendedTtlWire && systemTtl != PromptCacheHints.ExtendedTtlWire)
            systemTtl = PromptCacheHints.ExtendedTtlWire;

        var usesExtended = systemTtl == PromptCacheHints.ExtendedTtlWire || messageTtl == PromptCacheHints.ExtendedTtlWire;
        return (systemTtl, messageTtl, usesExtended);
    }

    private static string? TryReadTtlWire(AdditionalPropertiesDictionary? props, string key)
    {
        if (props is null || !props.TryGetValue(key, out var raw) || raw is null) return null;
        return raw switch
        {
            string s when string.Equals(s, PromptCacheHints.ExtendedTtlWire, StringComparison.OrdinalIgnoreCase) => PromptCacheHints.ExtendedTtlWire,
            string s when string.Equals(s, PromptCacheHints.ShortTtlWire, StringComparison.OrdinalIgnoreCase) => PromptCacheHints.ShortTtlWire,
            int i when i > 0 => PromptCacheHints.ToWireTtl(i),
            long l when l > 0 => PromptCacheHints.ToWireTtl((int)Math.Min(l, int.MaxValue)),
            JsonElement je when je.ValueKind == JsonValueKind.String => TryReadTtlWireString(je.GetString()),
            JsonElement je when je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var n) && n > 0 => PromptCacheHints.ToWireTtl(n),
            _ => null,
        };
    }

    private static string? TryReadTtlWireString(string? s) =>
        string.Equals(s, PromptCacheHints.ExtendedTtlWire, StringComparison.OrdinalIgnoreCase) ? PromptCacheHints.ExtendedTtlWire
        : string.Equals(s, PromptCacheHints.ShortTtlWire, StringComparison.OrdinalIgnoreCase) ? PromptCacheHints.ShortTtlWire
        : null;

    private static HashSet<(int MessageIndex, int BlockIndex)> SelectMessageBreakpoints(List<PreparedMessage> messages, int maxBreakpoints)
    {
        var result = new HashSet<(int, int)>();
        if (maxBreakpoints <= 0 || messages.Count == 0) return result;

        // Breakpoint 4: latest stable (non-thinking, non-volatile-tail) block.
        var latest = FindLastCacheable(messages, messages.Count - 1);
        if (latest is null) return result;
        result.Add(latest.Value);

        if (maxBreakpoints <= 1 || result.Count >= maxBreakpoints) return result;

        // Breakpoint 3: conversation history prefix (never displaced by explicit block-level markers on later steps).
        // Prefer (latest.MessageIndex - 2) when available: in standard tool-use / multi-turn loops
        // where each step adds an assistant + user/tool_result pair, (latest - 2) is the exact previous
        // turn's Breakpoint 4, guaranteeing a cache hit on the entire prior history.
        // Fall back to (latest.MessageIndex - 1) when the history only has 2 messages.
        if (latest.Value.MessageIndex >= 1)
        {
            var prefix = latest.Value.MessageIndex >= 2
                ? FindLastCacheable(messages, latest.Value.MessageIndex - 2)
                : null;
            prefix ??= FindLastCacheable(messages, latest.Value.MessageIndex - 1);

            if (prefix is not null && prefix.Value != latest.Value)
                result.Add(prefix.Value);
        }

        // Explicit block-level breakpoints (e.g. shared subagent context): applied when a slot remains.
        // On step 1 (latest.MessageIndex == 0), there is no history-prefix so a slot is available.
        for (var m = 0; m < messages.Count && result.Count < maxBreakpoints; m++)
        {
            var blocks = messages[m].Blocks;
            for (var b = 0; b < blocks.Count && result.Count < maxBreakpoints; b++)
            {
                if (blocks[b] is TextBlock { ExplicitCacheBreakpoint: true, IsCacheable: true })
                    result.Add((m, b));
            }
        }

        return result;
    }

    private static (int MessageIndex, int BlockIndex)? FindLastCacheable(List<PreparedMessage> messages, int maxMessageIndex)
    {
        for (var m = maxMessageIndex; m >= 0; m--)
        {
            var blocks = messages[m].Blocks;
            for (var b = blocks.Count - 1; b >= 0; b--)
            {
                if (blocks[b].IsCacheable)
                    return (m, b);
            }
        }
        return null;
    }

    private static IEnumerable<string> ExtractSystemTexts(ChatMessage msg)
    {
        var yielded = false;
        foreach (var tc in msg.Contents.OfType<TextContent>())
        {
            if (!string.IsNullOrWhiteSpace(tc.Text))
            {
                yielded = true;
                yield return tc.Text;
            }
        }
        if (!yielded && !string.IsNullOrWhiteSpace(msg.Text))
            yield return msg.Text;
    }

    private static List<PreparedBlock> ConvertContents(ChatMessage msg, bool isTrailingSystem)
    {
        var blocks = new List<PreparedBlock>();
        foreach (var content in msg.Contents)
        {
            switch (content)
            {
                case TextReasoningContent reasoning:
                    // Anthropic rejects thinking blocks without a valid cryptographic signature.
                    if (string.IsNullOrEmpty(reasoning.ProtectedData)) break;
                    var isRedacted = reasoning.AdditionalProperties?.TryGetValue(RedactedThinkingKey, out var r) == true && r is true;
                    blocks.Add(isRedacted
                        ? new RedactedThinkingBlock(reasoning.ProtectedData)
                        : new ThinkingBlock(reasoning.Text ?? "", reasoning.ProtectedData));
                    break;

                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    var explicitBreakpoint = !isTrailingSystem
                        && text.AdditionalProperties?.TryGetValue(PromptCacheHints.ExplicitBreakpointProperty, out var bp) == true
                        && (bp is true || (bp is JsonElement je && je.ValueKind == JsonValueKind.True));
                    blocks.Add(new TextBlock(text.Text, isTrailingSystem, explicitBreakpoint));
                    break;

                case DataContent data:
                    blocks.AddRange(BuildDataBlocks(data, isTrailingSystem));
                    break;

                case FunctionCallContent call:
                    var inputJson = call.Arguments is { Count: > 0 }
                        ? JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions)
                        : "{}";
                    blocks.Add(new ToolUseBlock(call.CallId, call.Name, inputJson));
                    break;

                case FunctionResultContent result:
                    var resultText = result.Result switch
                    {
                        string s => s,
                        null when result.Exception is not null => result.Exception.Message,
                        null => "",
                        _ => JsonSerializer.Serialize(result.Result, AIJsonUtilities.DefaultOptions),
                    };
                    blocks.Add(new ToolResultBlock(result.CallId, resultText, result.Exception is not null));
                    break;
            }
        }

        if (blocks.Count == 0 && !string.IsNullOrEmpty(msg.Text))
            blocks.Add(new TextBlock(msg.Text, isTrailingSystem));

        return blocks;
    }

    private static IEnumerable<PreparedBlock> BuildDataBlocks(DataContent data, bool isTrailingSystem)
    {
        var media = Meshstead.Artifacts.ChatAttachmentPolicy.NormalizeDeclaredMime(data.MediaType);
        var base64 = !data.Data.IsEmpty
            ? Convert.ToBase64String(data.Data.Span)
            : !data.Base64Data.IsEmpty
                ? new string(data.Base64Data.Span)
                : null;

        if (media is not null && Meshstead.Artifacts.ChatAttachmentPolicy.IsImage(media))
        {
            if (!string.IsNullOrEmpty(base64))
                yield return new ImageBase64Block(media, base64);
            else if (data.Uri is { Length: > 0 } uri && (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                yield return new ImageUrlBlock(uri);
            yield break;
        }

        if (media == "application/pdf" && !string.IsNullOrEmpty(base64))
        {
            yield return new DocumentBase64Block("application/pdf", base64);
            yield break;
        }

        if (media is not null && (media.StartsWith("text/", StringComparison.Ordinal) || media is "application/json" or "application/xml") && !data.Data.IsEmpty)
        {
            var decoded = Meshstead.Turns.PromptAttachmentLoader.DecodeText(data.Data);
            yield return new TextBlock($"[Attachment: {data.Name ?? "file"} ({media})]\n{decoded}", isTrailingSystem);
            yield break;
        }

        if (data.Uri is { Length: > 0 } fallbackUri && (fallbackUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || fallbackUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) && media is null)
        {
            yield return new ImageUrlBlock(fallbackUri);
            yield break;
        }

        yield return new TextBlock($"[Attachment: {data.Name ?? "file"} ({media ?? "unknown"}) — not supported by this model]", isTrailingSystem);
    }

    private static List<AIFunctionDeclaration> ExtractTools(ChatOptions? options) =>
        options?.Tools is { Count: > 0 } tools
            ? tools.OfType<AIFunctionDeclaration>().ToList()
            : [];

    internal static bool SupportsExtendedThinking(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return true;
        var lower = modelId.Trim().ToLowerInvariant();
        if (lower.StartsWith("claude-3-5-", StringComparison.Ordinal)
            || lower.StartsWith("claude-3.5-", StringComparison.Ordinal)
            || lower.StartsWith("claude-3-haiku", StringComparison.Ordinal)
            || lower.StartsWith("claude-3-opus", StringComparison.Ordinal)
            || lower.StartsWith("claude-3-sonnet", StringComparison.Ordinal)
            || lower.StartsWith("claude-2", StringComparison.Ordinal))
            return false;
        return true;
    }

    private static int? ResolveThinkingBudget(ChatOptions? options, string? modelId)
    {
        if (!SupportsExtendedThinking(modelId))
            return null;

        if (options?.AdditionalProperties is { } props)
        {
            if (props.TryGetValue("thinking_budget_tokens", out var rawBudget) && TryPositiveInt(rawBudget, out var explicitBudget))
                return Math.Max(MinThinkingBudgetTokens, explicitBudget);
            if (props.TryGetValue("thinking", out var rawThinking) && rawThinking is true)
                return DefaultThinkingBudgetTokens;
        }

        return options?.Reasoning?.Effort switch
        {
            ReasoningEffort.Low => 2048,
            ReasoningEffort.Medium => 8192,
            ReasoningEffort.High => 16384,
            ReasoningEffort.ExtraHigh => 32768,
            _ => null,
        };
    }

    private static bool TryPositiveInt(object? value, out int result)
    {
        switch (value)
        {
            case int i when i > 0:
                result = i;
                return true;
            case long l when l is > 0 and <= int.MaxValue:
                result = (int)l;
                return true;
            case JsonElement je when je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var j) && j > 0:
                result = j;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static int ResolveMaxTokens(ChatOptions? options, int? thinkingBudget)
    {
        var requested = options?.MaxOutputTokens is > 0 ? options.MaxOutputTokens.Value : AnthropicEndpoint.DefaultMaxTokens;
        if (thinkingBudget is { } budget && requested <= budget)
            return budget + 4096;
        return requested;
    }

    private static void WriteToolChoice(Utf8JsonWriter writer, ChatOptions? options)
    {
        var disableParallel = options?.AllowMultipleToolCalls == false;
        switch (options?.ToolMode)
        {
            case NoneChatToolMode:
                writer.WriteStartObject("tool_choice");
                writer.WriteString("type", "none");
                writer.WriteEndObject();
                return;

            case RequiredChatToolMode req:
                writer.WriteStartObject("tool_choice");
                if (!string.IsNullOrEmpty(req.RequiredFunctionName))
                {
                    writer.WriteString("type", "tool");
                    writer.WriteString("name", req.RequiredFunctionName);
                }
                else
                {
                    writer.WriteString("type", "any");
                }
                if (disableParallel) writer.WriteBoolean("disable_parallel_tool_calls", true);
                writer.WriteEndObject();
                return;

            default:
                if (disableParallel)
                {
                    writer.WriteStartObject("tool_choice");
                    writer.WriteString("type", "auto");
                    writer.WriteBoolean("disable_parallel_tool_calls", true);
                    writer.WriteEndObject();
                }
                return;
        }
    }

    private static void WriteBlock(Utf8JsonWriter writer, PreparedBlock block, bool cache, string ttlWire)
    {
        writer.WriteStartObject();
        switch (block)
        {
            case TextBlock t:
                writer.WriteString("type", "text");
                writer.WriteString("text", t.Text);
                break;

            case ThinkingBlock th:
                writer.WriteString("type", "thinking");
                writer.WriteString("thinking", th.Thinking);
                writer.WriteString("signature", th.Signature);
                break;

            case RedactedThinkingBlock rth:
                writer.WriteString("type", "redacted_thinking");
                writer.WriteString("data", rth.Data);
                break;

            case ImageBase64Block img:
                writer.WriteString("type", "image");
                writer.WriteStartObject("source");
                writer.WriteString("type", "base64");
                writer.WriteString("media_type", img.MediaType);
                writer.WriteString("data", img.Base64);
                writer.WriteEndObject();
                break;

            case ImageUrlBlock url:
                writer.WriteString("type", "image");
                writer.WriteStartObject("source");
                writer.WriteString("type", "url");
                writer.WriteString("url", url.Url);
                writer.WriteEndObject();
                break;

            case DocumentBase64Block doc:
                writer.WriteString("type", "document");
                writer.WriteStartObject("source");
                writer.WriteString("type", "base64");
                writer.WriteString("media_type", doc.MediaType);
                writer.WriteString("data", doc.Base64);
                writer.WriteEndObject();
                break;

            case ToolUseBlock tu:
                writer.WriteString("type", "tool_use");
                writer.WriteString("id", tu.Id);
                writer.WriteString("name", tu.Name);
                writer.WritePropertyName("input");
                using (var doc = JsonDocument.Parse(tu.InputJson))
                    doc.RootElement.WriteTo(writer);
                break;

            case ToolResultBlock tr:
                writer.WriteString("type", "tool_result");
                writer.WriteString("tool_use_id", tr.ToolUseId);
                writer.WriteString("content", tr.Content);
                if (tr.IsError) writer.WriteBoolean("is_error", true);
                break;
        }
        if (cache && block.IsCacheable) WriteEphemeralCacheControl(writer, ttlWire);
        writer.WriteEndObject();
    }

    private static void WriteEphemeralCacheControl(Utf8JsonWriter writer, string ttlWire)
    {
        writer.WriteStartObject("cache_control");
        writer.WriteString("type", "ephemeral");
        if (ttlWire == PromptCacheHints.ExtendedTtlWire)
            writer.WriteString("ttl", PromptCacheHints.ExtendedTtlWire);
        writer.WriteEndObject();
    }

    private sealed class PreparedMessage(string role, List<PreparedBlock> blocks)
    {
        public string Role { get; } = role;
        public List<PreparedBlock> Blocks { get; } = blocks;
    }

    private abstract record PreparedBlock(bool IsCacheable);
    private sealed record TextBlock(string Text, bool IsVolatileTail, bool ExplicitCacheBreakpoint = false)
        : PreparedBlock(!IsVolatileTail && Text.Length > 0);
    private sealed record ThinkingBlock(string Thinking, string Signature) : PreparedBlock(false);
    private sealed record RedactedThinkingBlock(string Data) : PreparedBlock(false);
    private sealed record ImageBase64Block(string MediaType, string Base64) : PreparedBlock(true);
    private sealed record ImageUrlBlock(string Url) : PreparedBlock(true);
    private sealed record DocumentBase64Block(string MediaType, string Base64) : PreparedBlock(true);
    private sealed record ToolUseBlock(string Id, string Name, string InputJson) : PreparedBlock(true);
    private sealed record ToolResultBlock(string ToolUseId, string Content, bool IsError) : PreparedBlock(true);

    private enum BlockKind { Text, Thinking, RedactedThinking, ToolUse }

    private sealed class StreamState(string? defaultModel)
    {
        public string? MessageId { get; set; }
        public string? ResponseModel { get; set; } = defaultModel;
        public UsageAccumulator Usage { get; } = new();
        public Dictionary<int, StreamingBlock> Blocks { get; } = new();
        public bool UsageEmitted { get; set; }
    }

    private sealed class StreamingBlock(BlockKind kind)
    {
        public BlockKind Kind { get; } = kind;
        public string? ItemId { get; init; }
        public string? ToolCallId { get; init; }
        public string? ToolName { get; init; }
        public string? InitialInput { get; set; }
        public StringBuilder Signature { get; } = new();
        public StringBuilder Json { get; } = new();
    }

    private sealed class UsageAccumulator
    {
        public long? InputTokens { get; private set; }
        public long? OutputTokens { get; private set; }
        public long? CacheCreationInputTokens { get; private set; }
        public long? CacheReadInputTokens { get; private set; }
        public long? Ephemeral5mInputTokens { get; private set; }
        public long? Ephemeral1hInputTokens { get; private set; }

        public void Merge(JsonElement usage)
        {
            if (usage.ValueKind != JsonValueKind.Object) return;
            if (TryLong(usage, "input_tokens", out var input)) InputTokens = input;
            if (TryLong(usage, "output_tokens", out var output)) OutputTokens = output;
            if (TryLong(usage, "cache_creation_input_tokens", out var created)) CacheCreationInputTokens = created;
            if (TryLong(usage, "cache_read_input_tokens", out var read)) CacheReadInputTokens = read;
            if (usage.TryGetProperty("cache_creation", out var cc) && cc.ValueKind == JsonValueKind.Object)
            {
                if (TryLong(cc, "ephemeral_5m_input_tokens", out var c5m)) Ephemeral5mInputTokens = c5m;
                if (TryLong(cc, "ephemeral_1h_input_tokens", out var c1h)) Ephemeral1hInputTokens = c1h;
            }
        }

        public UsageDetails? ToUsageDetails()
        {
            if (InputTokens is null && OutputTokens is null && CacheCreationInputTokens is null && CacheReadInputTokens is null)
                return null;

            long? totalInput = InputTokens is not null || CacheCreationInputTokens is not null || CacheReadInputTokens is not null
                ? (InputTokens ?? 0) + (CacheCreationInputTokens ?? 0) + (CacheReadInputTokens ?? 0)
                : null;
            var total = totalInput is not null || OutputTokens is not null
                ? (totalInput ?? 0) + (OutputTokens ?? 0)
                : (long?)null;

            var additional = new AdditionalPropertiesDictionary<long>();
            if (InputTokens is { } uncached) additional["input_tokens"] = uncached;
            if (CacheCreationInputTokens is { } created) additional["cache_creation_input_tokens"] = created;
            if (CacheReadInputTokens is { } read) additional["cache_read_input_tokens"] = read;
            if (Ephemeral5mInputTokens is { } c5m) additional["cache_creation_ephemeral_5m_input_tokens"] = c5m;
            if (Ephemeral1hInputTokens is { } c1h) additional["cache_creation_ephemeral_1h_input_tokens"] = c1h;

            return new UsageDetails
            {
                InputTokenCount = totalInput,
                OutputTokenCount = OutputTokens,
                CachedInputTokenCount = CacheReadInputTokens,
                TotalTokenCount = total,
                AdditionalCounts = additional.Count > 0 ? additional : null,
            };
        }

        private static bool TryLong(JsonElement obj, string name, out long value)
        {
            if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value))
                return true;
            value = 0;
            return false;
        }
    }
}
