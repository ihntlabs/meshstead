using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;
using Meshstead.Agents;

namespace Meshstead.Providers;

/// <summary>
/// Builds a chat client from configuration: <c>openai-compatible</c> (DeepSeek, OpenCode Go,
/// OpenRouter, llama-swap) or <c>echo</c> (a dev provider).
/// </summary>
public sealed class OpenAiCompatibleClientFactory(IReadOnlyDictionary<string, ProviderSettings> providers, HttpClient? http = null) : IAgentChatClientFactory
{
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(10);

    public async Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct)
    {
        if (!providers.TryGetValue(provider, out var p) || p.Kind != ProviderKinds.OpenAiCompatible)
            return new ProviderModels(null); // echo takes any name; unknown providers are refused elsewhere

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            var (credential, options) = Connection(provider, p);
            var models = await new OpenAI.Models.OpenAIModelClient(credential, options).GetModelsAsync(timeout.Token);
            return new ProviderModels(models.Value.Select(m => m.Id).Order(StringComparer.Ordinal).ToList());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProviderModels(null, $"The provider didn't answer within {ListTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception e) when (e is ClientResultException or HttpRequestException or InvalidOperationException)
        {
            return new ProviderModels(null, ProviderErrors.Describe(e));
        }
    }

    private (ApiKeyCredential, OpenAIClientOptions) Connection(string name, ProviderSettings p)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(p.BaseUrl ?? throw new InvalidOperationException($"Provider '{name}' has no BaseUrl.")),
            // The turn's own retries (TurnSettings.RetryDelays) are the only ones. The SDK's three would stack
            // under each of ours and could outlast the turn's lease.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
        };
        if (http is not null) options.Transport = new HttpClientPipelineTransport(http);
        return (new ApiKeyCredential(p.ApiKey ?? throw new InvalidOperationException($"Provider '{name}' has no ApiKey.")), options);
    }

    public bool HasProvider(string provider) =>
        providers.TryGetValue(provider, out var p) && p.Kind is ProviderKinds.OpenAiCompatible or ProviderKinds.Echo;

    public IChatClient Create(AgentDefinition agent)
    {
        if (!providers.TryGetValue(agent.Provider, out var p))
            throw new InvalidOperationException($"Provider '{agent.Provider}' is not configured.");

        return p.Kind switch
        {
            ProviderKinds.Echo => new EchoChatClient(),
            ProviderKinds.OpenAiCompatible => Chat(agent, p),
            _ => throw new InvalidOperationException($"Provider '{agent.Provider}' has unsupported kind '{p.Kind}'."),
        };
    }

    private IChatClient Chat(AgentDefinition agent, ProviderSettings p)
    {
        var (credential, options) = Connection(agent.Provider, p);
        return new OpenAI.Chat.ChatClient(agent.Model, credential, options).AsIChatClient();
    }
}
