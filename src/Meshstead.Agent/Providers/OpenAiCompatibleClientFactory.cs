using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.Extensions.AI;
using OpenAI;
using Meshstead.Agents;

namespace Meshstead.Providers;

/// <summary>
/// Builds a chat client for a provider in the <see cref="ProviderDirectory"/>: <c>openai-compatible</c>
/// (DeepSeek, OpenCode Go, OpenRouter, llama-swap) or <c>echo</c> (a dev provider). Every client is wrapped
/// in a <see cref="ScrubbingChatClient"/> holding the provider's key, so no error past this factory carries it.
/// </summary>
public sealed class OpenAiCompatibleClientFactory(ProviderDirectory directory, HttpClient? http = null, TimeProvider? clock = null) : IAgentChatClientFactory
{
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a reported window is trusted before the provider is asked again.</summary>
    public static readonly TimeSpan WindowLifetime = TimeSpan.FromHours(1);

    /// <summary>How long a listing that failed, timed out or named no window is remembered as no answer.</summary>
    public static readonly TimeSpan NoWindowLifetime = TimeSpan.FromMinutes(5);

    private static readonly HttpClient SharedHttp = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Provider, string Model), (int? Window, DateTimeOffset Until)> windows = new();

    public async Task<int?> ContextWindowAsync(string provider, string model, CancellationToken ct)
    {
        var key = (provider.ToUpperInvariant(), model);
        var now = time.GetUtcNow();
        if (windows.TryGetValue(key, out var cached) && cached.Until > now) return cached.Window;

        var window = await AskWindowAsync(provider, model, ct);
        // A window is good for an hour; no answer is asked again in five minutes.
        windows[key] = (window, now + (window is null ? NoWindowLifetime : WindowLifetime));
        return window;
    }

    /// <summary>
    /// Reads the raw JSON of <c>GET {BaseUrl}/models</c>: the SDK's model list drops the fields that carry a window.
    /// Every failure is null. Nothing from a failure is kept or logged, so the key cannot travel with it.
    /// </summary>
    private async Task<int?> AskWindowAsync(string provider, string model, CancellationToken ct)
    {
        var p = await directory.FindAsync(provider, ct);
        // Echo takes any name and has no window; unknown providers are refused elsewhere.
        if (p is not { Kind: ProviderKinds.OpenAiCompatible, KeyUnreadable: false, BaseUrl: { } baseUrl, ApiKey: { } key }) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await (http ?? SharedHttp).SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            return ContextWindows.FromModelsJson(await response.Content.ReadAsStringAsync(timeout.Token), model);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Timed out, refused, or an address that is not one. Reported as no window, never thrown: an exception
            // that left here could carry the key into a log.
            return null;
        }
    }

    public async Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct)
    {
        var p = await directory.FindAsync(provider, ct);
        if (p is not { Kind: ProviderKinds.OpenAiCompatible })
            return new ProviderModels(null); // echo takes any name; unknown providers are refused elsewhere
        if (p.KeyUnreadable) return new ProviderModels(null, ProviderDirectory.UnreadableKey(provider));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            var (credential, options) = Connection(p);
            var models = await new OpenAI.Models.OpenAIModelClient(credential, options).GetModelsAsync(timeout.Token);
            return new ProviderModels(models.Value.Select(m => m.Id).Order(StringComparer.Ordinal).ToList());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProviderModels(null, $"The provider didn't answer within {ListTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Reported, never thrown: an exception that left here could carry the key into a log.
            return new ProviderModels(null, ProviderErrors.Scrub(ProviderErrors.Describe(e), p.ApiKey));
        }
    }

    private (ApiKeyCredential, OpenAIClientOptions) Connection(ResolvedProvider p)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(p.BaseUrl ?? throw Unusable($"Provider '{p.Name}' has no BaseUrl.")),
            // The turn's own retries (TurnSettings.RetryDelays) are the only ones. The SDK's three would stack
            // under each of ours and could outlast the turn's lease.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
        };
        if (http is not null) options.Transport = new HttpClientPipelineTransport(http);
        return (new ApiKeyCredential(p.ApiKey ?? throw Unusable($"Provider '{p.Name}' has no ApiKey.")), options);
    }

    public async Task<bool> HasProviderAsync(string provider, CancellationToken ct) =>
        await directory.FindAsync(provider, ct) is { Kind: ProviderKinds.OpenAiCompatible or ProviderKinds.Echo };

    public async Task<IChatClient> CreateAsync(AgentDefinition agent, CancellationToken ct)
    {
        var p = await directory.FindAsync(agent.Provider, ct)
            ?? throw Unusable($"Provider '{agent.Provider}' is not configured.");

        return p.Kind switch
        {
            ProviderKinds.Echo => new ScrubbingChatClient(new EchoChatClient(), null),
            ProviderKinds.OpenAiCompatible => Chat(agent, p),
            _ => throw Unusable($"Provider '{agent.Provider}' has unsupported kind '{p.Kind}'."),
        };
    }

    private IChatClient Chat(AgentDefinition agent, ResolvedProvider p)
    {
        if (p.KeyUnreadable) throw Unusable(ProviderDirectory.UnreadableKey(p.Name));
        try
        {
            var (credential, options) = Connection(p);
            return new ScrubbingChatClient(new ReasoningReplayChatClient(new OpenAI.Chat.ChatClient(agent.Model, credential, options).AsIChatClient()), p.ApiKey);
        }
        catch (Exception e) when (e is not ProviderException)
        {
            // A malformed address or an empty key in configuration: the SDK's own error, scrubbed like any other.
            throw Unusable(ProviderErrors.Scrub(ProviderErrors.Describe(e), p.ApiKey));
        }
    }

    private static ProviderException Unusable(string message) => new(message, ErrorDecision.Fail, null);
}
