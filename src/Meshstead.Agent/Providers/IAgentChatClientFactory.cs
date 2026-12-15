using Microsoft.Extensions.AI;
using Meshstead.Agents;

namespace Meshstead.Providers;

/// <summary>
/// Builds the chat client for an agent's provider. Every client it returns raises only
/// <see cref="ProviderException"/>s (or cancellation), with the provider's key scrubbed out.
/// </summary>
public interface IAgentChatClientFactory
{
    /// <summary>True when <paramref name="provider"/> exists, in configuration or stored, with a supported kind.</summary>
    Task<bool> HasProviderAsync(string provider, CancellationToken ct);

    /// <summary>
    /// The chat client for <paramref name="agent"/>'s provider and model. Throws <see cref="ProviderException"/>
    /// when the provider is missing, of an unsupported kind, or has no usable key or address.
    /// </summary>
    Task<IChatClient> CreateAsync(AgentDefinition agent, CancellationToken ct);

    /// <summary>
    /// The model ids <paramref name="provider"/> offers. <c>Models</c> is null when the provider takes
    /// any name (echo) or could not be asked, in which case <c>Error</c> says why, with the key scrubbed out.
    /// </summary>
    Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct);

    /// <summary>
    /// The context window <paramref name="provider"/> reports for <paramref name="model"/>, or null when it reports
    /// none, takes any name (echo), or could not be asked. Never throws for a provider's failure, and never
    /// carries the key anywhere.
    /// </summary>
    Task<int?> ContextWindowAsync(string provider, string model, CancellationToken ct);
}

public sealed record ProviderModels(IReadOnlyList<string>? Models, string? Error = null);

/// <summary>One entry under <c>Meshstead:Providers:&lt;name&gt;</c>.</summary>
public sealed record ProviderSettings(string Kind, string? BaseUrl, string? ApiKey)
{
    /// <summary>Leaves the key out, so the record never prints it.</summary>
    public override string ToString() => $"{nameof(ProviderSettings)} {{ Kind = {Kind}, BaseUrl = {BaseUrl} }}";
}

public static class ProviderKinds
{
    public const string OpenAiCompatible = "openai-compatible";
    public const string Echo = "echo";
    /// <summary>A linked ChatGPT account (stored only, at most one per org).</summary>
    public const string ChatGptAccount = "chatgpt-account";
    public const string Anthropic = "anthropic";
    public const string Gemini = "gemini";
}
