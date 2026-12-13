#pragma warning disable OPENAI001 // the Responses API surface is marked experimental in OpenAI 2.14.0
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Meshstead.Providers.ChatGpt;

/// <summary>Everything specific to the Codex endpoint a ChatGPT sign-in reaches, in one place.</summary>
public static class ChatGptEndpoint
{
    /// <summary>The Codex endpoint; the SDK appends <c>/responses</c>.</summary>
    public const string BaseUrl = "https://chatgpt.com/backend-api/codex";

    /// <summary>The client the endpoint expects to be talking to.</summary>
    public const string Originator = "codex_cli_rs";

    /// <summary>The beta header the endpoint expects.</summary>
    public const string Beta = "responses=experimental";

    /// <summary>The client version the model listing is asked for (the one the Codex CLI's own cache was written by).</summary>
    public const string ClientVersion = "0.171.0";

    /// <summary><c>GET {BaseUrl}/models</c> with the account's headers.</summary>
    public static HttpRequestMessage ModelsRequest(ChatGptCredential c)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/models?client_version={ClientVersion}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.AccessToken);
        request.Headers.Add("chatgpt-account-id", c.AccountId);
        request.Headers.Add("OpenAI-Beta", Beta);
        request.Headers.Add("originator", Originator);
        return request;
    }

    /// <summary>
    /// The models a listing offers (<c>supported_in_api</c> and <c>visibility == "list"</c>), each with its window:
    /// <c>context_window * effective_context_window_percent / 100</c>, the percent counting as 100 when absent.
    /// </summary>
    public static IReadOnlyList<(string Slug, int? Window)> ReadModels(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) return [];
        var listed = new List<(string, int?)>();
        foreach (var m in models.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("slug", out var slug) || slug.ValueKind != JsonValueKind.String) continue;
            if (!(m.TryGetProperty("supported_in_api", out var api) && api.ValueKind == JsonValueKind.True)) continue;
            if (!(m.TryGetProperty("visibility", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == "list")) continue;
            int? window = null;
            if (m.TryGetProperty("context_window", out var w) && w.TryGetInt64(out var size) && size > 0)
            {
                var percent = m.TryGetProperty("effective_context_window_percent", out var pc) && pc.TryGetInt64(out var p) && p is > 0 and <= 100 ? p : 100;
                window = (int)Math.Min(int.MaxValue, size * percent / 100);
            }
            listed.Add((slug.GetString()!, window));
        }
        return listed;
    }

    /// <summary>
    /// <paramref name="options"/> (or new ones) with the per-call Responses options the endpoint needs: nothing stored
    /// server side, encrypted reasoning returned so it can be sent back, and a reasoning summary. When
    /// <c>options.Reasoning.Effort</c> is set, forwards it as <see cref="ResponseReasoningOptions.ReasoningEffortLevel"/>;
    /// otherwise leaves effort unset so the model's own default applies. The caller's tools and tool mode are kept.
    /// </summary>
    public static ChatOptions WithResponseOptions(ChatOptions? options)
    {
        var copy = options?.Clone() ?? new ChatOptions();
        var effort = ToResponseEffort(copy.Reasoning?.Effort);
        copy.RawRepresentationFactory = _ =>
        {
            var reasoning = new ResponseReasoningOptions
            {
                ReasoningSummaryVerbosity = ResponseReasoningSummaryVerbosity.Auto,
            };
            if (effort is { } level)
                reasoning.ReasoningEffortLevel = level;
            return new CreateResponseOptions
            {
                StoredOutputEnabled = false,
                IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent },
                ReasoningOptions = reasoning,
            };
        };
        return copy;
    }

    internal static ResponseReasoningEffortLevel? ToResponseEffort(ReasoningEffort? effort) => effort switch
    {
        ReasoningEffort.Low => ResponseReasoningEffortLevel.Low,
        ReasoningEffort.Medium => ResponseReasoningEffortLevel.Medium,
        ReasoningEffort.High => ResponseReasoningEffortLevel.High,
        ReasoningEffort.ExtraHigh => ResponseReasoningEffortLevel.High,
        _ => (ResponseReasoningEffortLevel?)null,
    };
}
