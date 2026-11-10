using System.ClientModel;
using Microsoft.Extensions.AI;
using OpenAI;
using Porchlight.Agents;

namespace Porchlight.Providers;

/// <summary>
/// Builds a chat client from configuration: <c>openai-compatible</c> (DeepSeek, OpenCode Go,
/// OpenRouter, llama-swap) or <c>echo</c> (a dev provider).
/// </summary>
public sealed class OpenAiCompatibleClientFactory(IReadOnlyDictionary<string, ProviderSettings> providers) : IAgentChatClientFactory
{
    public bool HasProvider(string provider) =>
        providers.TryGetValue(provider, out var p) && p.Kind is ProviderKinds.OpenAiCompatible or ProviderKinds.Echo;

    public IChatClient Create(AgentDefinition agent)
    {
        if (!providers.TryGetValue(agent.Provider, out var p))
            throw new InvalidOperationException($"Provider '{agent.Provider}' is not configured.");

        return p.Kind switch
        {
            ProviderKinds.Echo => new EchoChatClient(),
            ProviderKinds.OpenAiCompatible => new OpenAI.Chat.ChatClient(
                    agent.Model,
                    new ApiKeyCredential(p.ApiKey ?? throw new InvalidOperationException($"Provider '{agent.Provider}' has no ApiKey.")),
                    new OpenAIClientOptions { Endpoint = new Uri(p.BaseUrl ?? throw new InvalidOperationException($"Provider '{agent.Provider}' has no BaseUrl.")) })
                .AsIChatClient(),
            _ => throw new InvalidOperationException($"Provider '{agent.Provider}' has unsupported kind '{p.Kind}'."),
        };
    }
}
