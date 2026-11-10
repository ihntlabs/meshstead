using Microsoft.Extensions.AI;
using Porchlight.Agents;

namespace Porchlight.Providers;

public interface IAgentChatClientFactory
{
    /// <summary>True when <paramref name="provider"/> is configured with a supported kind.</summary>
    bool HasProvider(string provider);

    IChatClient Create(AgentDefinition agent);
}

/// <summary>One entry under <c>Porchlight:Providers:&lt;name&gt;</c>. Keys come only from configuration.</summary>
public sealed record ProviderSettings(string Kind, string? BaseUrl, string? ApiKey);

public static class ProviderKinds
{
    public const string OpenAiCompatible = "openai-compatible";
    public const string Echo = "echo";
}
