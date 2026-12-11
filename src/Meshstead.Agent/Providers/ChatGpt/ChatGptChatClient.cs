#pragma warning disable OPENAI001 // the Responses API surface is marked experimental in OpenAI 2.14.0
#pragma warning disable MEAI001 // so is MEAI's Responses adapter
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Meshstead.Providers.ChatGpt;

/// <summary>
/// The access token and account id for one call. <see cref="Revision"/> changes on every refresh and every sign-in, so a
/// 401 can say which credential failed. Neither secret is ever serialized or printed.
/// </summary>
public sealed record ChatGptCredential([property: JsonIgnore] string AccessToken, [property: JsonIgnore] string AccountId, Guid Revision)
{
    public override string ToString() => $"ChatGptCredential {{ Revision = {Revision} }}";
}

/// <summary>
/// A chat client on a linked ChatGPT account: MEAI's Responses adapter pointed at the Codex endpoint, with the account
/// headers, one refresh and retry on a 401, and every terminal failure (HTTP or inside the stream) turned into a
/// <see cref="ProviderException"/> scrubbed of every token it used. Streams only; <see cref="StreamingOnlyChatClient"/>
/// assembles a whole response.
/// </summary>
public sealed class ChatGptChatClient(string model, Func<Guid?, CancellationToken, Task<ChatGptCredential>> credential, HttpClient? http) : IChatClient
{
    private static readonly HttpClient SharedHttp = new();

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (prompt, instructions) = Prepare(messages);
        var callOptions = ChatGptEndpoint.WithResponseOptions(options);
        callOptions.Instructions = instructions;

        var used = new List<string>();
        var current = await credential(null, cancellationToken);
        used.Add(current.AccessToken);
        used.Add(current.AccountId);

        for (var attempt = 0; ; attempt++)
        {
            var yielded = false;
            var retry = false;
            await using var updates = Client(current).GetStreamingResponseAsync(prompt, callOptions, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                ChatResponseUpdate update;
                try
                {
                    if (!await updates.MoveNextAsync()) break;
                    update = updates.Current;
                }
                catch (ClientResultException e) when (e.Status == 401 && !yielded && attempt == 0)
                {
                    retry = true;
                    break;
                }
                catch (Exception e) when (e is not OperationCanceledException and not ProviderException)
                {
                    throw Failure(e, used);
                }

                if (Terminal(update) is { } error) throw StreamFailure(error, used);
                yielded = true;
                yield return update;
            }

            if (!retry) yield break;
            current = await credential(current.Revision, cancellationToken);
            used.Add(current.AccessToken);
            used.Add(current.AccountId);
        }
    }

    /// <summary>
    /// The prompt as the endpoint takes it. The leading system messages become top-level instructions (a system input
    /// item is refused with 400); a later system message stays where it is as a developer message, so a note meant to
    /// come last still does. Reasoning without encrypted content is dropped: the endpoint can't use a bare summary.
    /// </summary>
    private static (List<ChatMessage> Prompt, string Instructions) Prepare(IEnumerable<ChatMessage> messages)
    {
        var lead = new List<string>();
        var prompt = new List<ChatMessage>();
        foreach (var m in messages)
        {
            if (m.Role == ChatRole.System)
            {
                if (prompt.Count == 0) lead.Add(m.Text);
                else prompt.Add(new ChatMessage(Developer, m.Text));
                continue;
            }
            var kept = m.Contents.Where(c => c is not TextReasoningContent { ProtectedData: null }).ToList();
            prompt.Add(new ChatMessage(m.Role, kept) { AuthorName = m.AuthorName, MessageId = m.MessageId, AdditionalProperties = m.AdditionalProperties });
        }
        return (prompt, string.Join("\n\n", lead));
    }

    private static readonly ChatRole Developer = new("developer");

    private IChatClient Client(ChatGptCredential c)
    {
        var options = new ResponsesClientOptions
        {
            Endpoint = new Uri(ChatGptEndpoint.BaseUrl),
            // The turn's own retries are the only ones, as for every provider.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            Transport = new HttpClientPipelineTransport(http ?? SharedHttp),
        };
        options.AddPolicy(new AccountHeaders(c.AccountId), PipelinePosition.PerCall);
        return new ResponsesClient(new ApiKeyCredential(c.AccessToken), options).AsIChatClient(model);
    }

    /// <summary>The error object of a terminal failure inside the stream, or null for an ordinary update.</summary>
    private static string? Terminal(ChatResponseUpdate update)
    {
        if (update.Contents.OfType<ErrorContent>().FirstOrDefault() is { } error)
            return JsonSerializer.Serialize(new { code = error.ErrorCode, message = error.Message });
        if (update.RawRepresentation is not IPersistableModel<object> raw) return null;

        using var doc = JsonDocument.Parse(ModelReaderWriter.Write(raw, ModelReaderWriterOptions.Json));
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        switch (type)
        {
            case "error":
                return (root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root).GetRawText();
            case "response.failed":
                return root.TryGetProperty("response", out var r) && r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object
                    ? e.GetRawText()
                    : "{}";
            case "response.incomplete":
                update.FinishReason = ChatFinishReason.Length; // MEAI leaves it unset; the handler's cut-off handling applies
                return null;
            default:
                return null;
        }
    }

    private static ProviderException StreamFailure(string errorJson, List<string> used)
    {
        if (UsageLimit.TryRead(errorJson, DateTimeOffset.UtcNow, out var resetsIn))
            return new ProviderException(UsageLimit.Message(resetsIn), ErrorDecision.Fail, null, usageLimit: true);

        using var doc = JsonDocument.Parse(errorJson);
        var code = Text(doc.RootElement, "code");
        var message = Text(doc.RootElement, "message") ?? "The ChatGPT account's answer failed.";
        var decision = code == "server_is_overloaded" ? ErrorDecision.Retry : ErrorDecisions.Decide(null, message);
        return new ProviderException(Scrub(code is null ? message : $"{code}: {message}", used), decision, null);
    }

    private static ProviderException Failure(Exception e, List<string> used)
    {
        var status = e is ClientResultException { Status: > 0 } c ? c.Status : (int?)null;
        TimeSpan? retryAfter = e is ClientResultException cre && cre.GetRawResponse()?.Headers.TryGetValue("Retry-After", out var rawRetry) == true
            ? RetryAfterParser.Parse(rawRetry, DateTimeOffset.UtcNow)
            : null;
        if (status == 429 && Body(e) is { } body && UsageLimit.TryRead(body, DateTimeOffset.UtcNow, out var resetsIn))
            return new ProviderException(UsageLimit.Message(resetsIn), ErrorDecision.Fail, status, usageLimit: true, retryAfter: retryAfter);
        return new ProviderException(Scrub(ProviderErrors.Describe(e), used), ErrorDecisions.Decide(e), status, retryAfter: retryAfter);
    }

    /// <summary>The error object of an HTTP error body (<c>{"error":{…}}</c>, or the body itself).</summary>
    private static string? Body(Exception e)
    {
        try
        {
            var content = (e as ClientResultException)?.GetRawResponse()?.Content;
            if (content is null) return null;
            using var doc = JsonDocument.Parse(content);
            return doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                ? error.GetRawText()
                : doc.RootElement.GetRawText();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Scrub(string text, List<string> used) => used.Aggregate(text, ProviderErrors.Scrub);

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }

    /// <summary>The three headers the endpoint wants beside the bearer token.</summary>
    private sealed class AccountHeaders(string accountId) : PipelinePolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Set(message);
            ProcessNext(message, pipeline, currentIndex);
        }

        public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Set(message);
            return ProcessNextAsync(message, pipeline, currentIndex);
        }

        private void Set(PipelineMessage message)
        {
            message.Request.Headers.Set("chatgpt-account-id", accountId);
            message.Request.Headers.Set("OpenAI-Beta", ChatGptEndpoint.Beta);
            message.Request.Headers.Set("originator", ChatGptEndpoint.Originator);
        }
    }
}
