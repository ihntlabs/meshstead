using System.ClientModel;

namespace Meshstead.Providers;

/// <summary>What an agent turn should do after a model-provider call fails.</summary>
public enum ErrorDecision
{
    /// <summary>The call is transient; retry it after a delay.</summary>
    Retry,

    /// <summary>The conversation exceeds the provider's limits; compact it, then retry.</summary>
    Compress,

    /// <summary>The call will not succeed on retry; fail the turn.</summary>
    Fail,
}

/// <summary>Decides whether a failed model-provider call should be retried, compacted, or fail the turn.</summary>
public static class ErrorDecisions
{
    /// <summary>The production retry schedule: 2 s, then 8 s, then 30 s.</summary>
    public static readonly IReadOnlyList<TimeSpan> ProductionRetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(30),
    ];

    /// <summary>Messages that mean the conversation no longer fits the provider's context.</summary>
    private static readonly string[] CompressMarkers =
    [
        "context length",
        "context_length",
        "context window",
        "maximum context",
        "too many tokens",
        "prompt is too long",
        "request too large",
        // llama.cpp's server: "request (… tokens) exceeds the available context size (… tokens)", "… larger than the max
        // context size …" (HTTP 400, exceed_context_size_error) and "Context size has been exceeded." (a decode failure).
        "context size",
        // Google Gemini: "The input token count (X) exceeds the maximum number of tokens allowed (Y)."
        "input token count",
        "exceeds the maximum number of tokens",
    ];

    /// <summary>HTTP status codes that are worth another attempt.</summary>
    private static readonly HashSet<int> RetryStatuses =
    [
        408, 409, 425, 429, 500, 502, 503, 504, 529,
    ];

    /// <summary>
    /// Decides from an HTTP status and an error message. First match wins:
    /// a context-overflow status or message means <see cref="ErrorDecision.Compress"/>;
    /// a known transient status means <see cref="ErrorDecision.Retry"/>; anything else fails the turn.
    /// </summary>
    public static ErrorDecision Decide(int? httpStatus, string message)
    {
        if (httpStatus is 413 || Compresses(message)) return ErrorDecision.Compress;
        if (httpStatus is not null && RetryStatuses.Contains(httpStatus.Value)) return ErrorDecision.Retry;
        return ErrorDecision.Fail;
    }

    /// <summary>
    /// Decides from an exception. First match wins:
    /// a <see cref="ProviderException"/> carries its own decision, taken from the original error;
    /// a transport failure (<see cref="HttpRequestException"/> or <see cref="IOException"/>, including one
    /// wrapped by the SDK's <see cref="ClientResultException"/> with no status) means
    /// <see cref="ErrorDecision.Retry"/>; any other <see cref="ClientResultException"/> is judged by its
    /// status and message; anything else (including cancellation: a timeout is not retried) fails the turn.
    /// </summary>
    public static ErrorDecision Decide(Exception e)
    {
        if (e is ProviderException p) return p.Decision;
        if (e is HttpRequestException or IOException) return ErrorDecision.Retry;
        if (e is ClientResultException c)
        {
            if (c.Status == 0 && c.InnerException is HttpRequestException or IOException)
                return ErrorDecision.Retry;
            return Decide(c.Status == 0 ? null : c.Status, ProviderErrors.Describe(c));
        }
        return ErrorDecision.Fail;
    }

    /// <summary>True when the message names a context-overflow or payload-size limit (ordinal, ignoring case).</summary>
    private static bool Compresses(string? message) =>
        message is not null && CompressMarkers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));
}
