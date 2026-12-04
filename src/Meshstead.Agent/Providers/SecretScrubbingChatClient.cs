using System.Runtime.CompilerServices;
using System.Text.Json;
using Meshstead.Secrets;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Meshstead.Providers;

/// <summary>
/// The one place a prompt is checked before it leaves for a provider: before every call, the held secrets are listed
/// (<see cref="IKnownSecrets"/>, all sources, now), and the inner client is handed a copy of the messages with every one of
/// them taken out, in every spelling, of each text, each tool result and each
/// call's arguments (<see cref="SecretForms.ScrubContent"/>). So nothing stored before a secret was saved, a pasted key, a summary or
/// an old result, reaches a model holding it. The messages given are not changed. When the secrets can't be listed, no call is made:
/// it fails with <see cref="SecretForms.PromptNotChecked"/>, the rule a call's arguments follow (<see cref="SecretForms.NotChecked"/>),
/// as a transient fault (the turn tries again) when the database blipped (<see cref="DatabaseFaults"/>). Each source's secrets count
/// from its own floor (<see cref="IKnownSecrets.ContentFloor"/>); a secret a source can't open is skipped by the source.
/// The log says how many were taken out, and a listing error's type: never a value.
/// </summary>
public sealed class SecretScrubbingChatClient(IChatClient inner, IEnumerable<IKnownSecrets> secrets, ILogger logger) : DelegatingChatClient(inner)
{
    /// <summary><paramref name="inner"/>, checked before every call. Every client a turn or a summary calls is wrapped so.</summary>
    public static IChatClient Wrap(IChatClient inner, IEnumerable<IKnownSecrets> secrets, ILogger logger) =>
        new SecretScrubbingChatClient(inner, secrets, logger);

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        await base.GetResponseAsync(await ScrubbedAsync(messages, cancellationToken), options, cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var scrubbed = await ScrubbedAsync(messages, cancellationToken);
        await foreach (var update in base.GetStreamingResponseAsync(scrubbed, options, cancellationToken))
            yield return update;
    }

    private async Task<List<ChatMessage>> ScrubbedAsync(IEnumerable<ChatMessage> messages, CancellationToken ct)
    {
        HeldSecrets held;
        HeldSecrets arguments;
        try
        {
            var listed = new List<string>();
            foreach (var source in secrets) listed.AddRange(source.ForContent(await source.ListAsync(ct)));
            // Prepared once for the whole prompt: every message is searched for every spelling in one pass.
            held = HeldSecrets.Of(listed);
            // A past call's arguments are shown as the rule they were stored by: no view makes the model see its own write as the marker.
            arguments = HeldSecrets.ForArguments(listed);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // A database blip is the turn's to retry (its retry delays, then it fails); anything else fails it now. Either way nothing is sent.
            var transient = DatabaseFaults.IsTransient(e);
            logger.LogWarning("The held secrets could not be listed ({Error}, {Kind}); the prompt was not sent", e.GetType().Name,
                transient ? "transient" : "not transient");
            // Built anew, with no inner exception: nothing a source threw travels on. Marked not sent: the provider was never asked, so it
            // is not passed over and the step does not move to a backup (ProviderFallback.ReasonFor).
            throw new ProviderException(SecretForms.PromptNotChecked, transient ? ErrorDecision.Retry : ErrorDecision.Fail, null, notSent: true);
        }

        var removed = 0;
        var copy = new List<ChatMessage>();
        foreach (var message in messages)
        {
            var contents = new List<AIContent>(message.Contents.Count);
            foreach (var content in message.Contents) contents.Add(Scrubbed(content, held, arguments, ref removed));
            var clone = message.Clone();
            clone.Contents = contents;
            copy.Add(clone);
        }
        if (removed > 0) logger.LogInformation("{Count} held secret(s) were taken out of a prompt before it was sent", removed);
        return copy;
    }

    /// <summary><paramref name="content"/> as it is when it holds none of <paramref name="held"/>; else a copy without them.</summary>
    private AIContent Scrubbed(AIContent content, HeldSecrets held, HeldSecrets arguments, ref int removed)
    {
        int n;
        switch (content)
        {
            case TextContent text:
                var scrubbedText = SecretForms.ScrubContent(text.Text ?? "", held, out n);
                if (n == 0) return content;
                removed += n;
                return new TextContent(scrubbedText) { AdditionalProperties = text.AdditionalProperties };
            case TextReasoningContent reasoning:
                var scrubbedReasoning = SecretForms.ScrubContent(reasoning.Text ?? "", held, out n);
                if (n == 0) return content;
                removed += n;
                // The encrypted part and the item id stay: only the provider can read the one, and the other is not text.
                return new TextReasoningContent(scrubbedReasoning)
                {
                    ProtectedData = reasoning.ProtectedData,
                    AdditionalProperties = reasoning.AdditionalProperties,
                };
            case FunctionResultContent result when result.Result is not null:
                var given = result.Result as string ?? JsonSerializer.Serialize(result.Result, AIJsonUtilities.DefaultOptions);
                var scrubbedResult = SecretForms.ScrubContent(given, held, out n);
                if (n == 0) return content;
                removed += n;
                return new FunctionResultContent(result.CallId, scrubbedResult);
            case FunctionCallContent call when call.Arguments is { Count: > 0 }:
                var json = JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions);
                var scrubbedJson = SecretForms.ScrubPrepared(json, arguments);
                if (ReferenceEquals(scrubbedJson, json) || scrubbedJson == json) return content;
                removed++;
                return new FunctionCallContent(call.CallId, call.Name,
                    JsonSerializer.Deserialize<Dictionary<string, object?>>(scrubbedJson, AIJsonUtilities.DefaultOptions));
            case DataContent data:
                var media = Meshstead.Artifacts.ChatAttachmentPolicy.NormalizeDeclaredMime(data.MediaType);
                if (media is not null && (media.StartsWith("text/", StringComparison.Ordinal) || media is "application/json" or "application/xml") && !data.Data.IsEmpty)
                {
                    var decoded = System.Text.Encoding.UTF8.GetString(data.Data.Span);
                    var scrubbedDataText = SecretForms.ScrubContent(decoded, held, out n);
                    if (n == 0 && (string.IsNullOrEmpty(data.Name) || SecretForms.ScrubContent(data.Name, held, out _) == data.Name))
                        return content;
                    if (n > 0) removed += n;
                    var nameRemoved = 0;
                    var scrubbedName = data.Name is null ? null : SecretForms.ScrubContent(data.Name, held, out nameRemoved);
                    removed += nameRemoved;
                    return new DataContent(System.Text.Encoding.UTF8.GetBytes(scrubbedDataText), data.MediaType)
                    {
                        Name = scrubbedName,
                        AdditionalProperties = data.AdditionalProperties,
                    };
                }
                if (!string.IsNullOrEmpty(data.Name))
                {
                    var scrubbedName = SecretForms.ScrubContent(data.Name, held, out n);
                    if (n > 0)
                    {
                        removed += n;
                        return new DataContent(data.Data, data.MediaType)
                        {
                            Name = scrubbedName,
                            AdditionalProperties = data.AdditionalProperties,
                        };
                    }
                }
                return content;
            default:
                // The prompt builder makes none other today; one that appears is passed on as it is, and said.
                logger.LogDebug("A prompt part of type {Type} was sent unchecked", content.GetType().Name);
                return content;
        }
    }
}
