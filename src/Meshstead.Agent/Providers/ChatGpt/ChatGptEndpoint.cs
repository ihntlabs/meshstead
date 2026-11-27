#pragma warning disable OPENAI001 // the Responses API surface is marked experimental in OpenAI 2.14.0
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

    /// <summary>
    /// <paramref name="options"/> (or new ones) with the per-call Responses options the endpoint needs: nothing stored
    /// server side, encrypted reasoning returned so it can be sent back, and a reasoning summary. No effort is set: the
    /// model's own default applies. The caller's tools and tool mode are kept.
    /// </summary>
    public static ChatOptions WithResponseOptions(ChatOptions? options)
    {
        var copy = options?.Clone() ?? new ChatOptions();
        copy.RawRepresentationFactory = _ => new CreateResponseOptions
        {
            StoredOutputEnabled = false,
            IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent },
            ReasoningOptions = new() { ReasoningSummaryVerbosity = ResponseReasoningSummaryVerbosity.Auto },
        };
        return copy;
    }
}
