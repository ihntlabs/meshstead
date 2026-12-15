using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.Extensions.AI;
using OpenAI;
using Meshstead.Agents;
using Meshstead.Providers.Anthropic;
using Meshstead.Providers.ChatGpt;
using Meshstead.Providers.Gemini;

namespace Meshstead.Providers;

/// <summary>
/// Builds a chat client for a provider in the <see cref="ProviderDirectory"/>: <c>openai-compatible</c>
/// (DeepSeek, OpenCode Go, OpenRouter, llama-swap) or <c>echo</c> (a dev provider). Every client is wrapped
/// in a <see cref="ScrubbingChatClient"/> holding the provider's key, so no error past this factory carries it.
/// </summary>
/// A <c>chatgpt-account</c> provider (stored only) runs on the org's linked ChatGPT account through <paramref name="accounts"/>.
public sealed class OpenAiCompatibleClientFactory(ProviderDirectory directory, HttpClient? http = null, TimeProvider? clock = null,
    ChatGptAccounts? accounts = null) : IAgentChatClientFactory, IProviderConnectionTester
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
        if (IsChatGpt(p)) return (await ChatGptModelsAsync(p!, ct)).FirstOrDefault(m => m.Slug == model).Window;
        if (p is { Kind: ProviderKinds.Anthropic }) return await AnthropicWindowAsync(p, model, ct);
        if (p is { Kind: ProviderKinds.Gemini }) return await GeminiWindowAsync(p, model, ct);
        // Echo takes any name and has no window; unknown providers are refused elsewhere.
        if (p is not { Kind: ProviderKinds.OpenAiCompatible, KeyUnreadable: false, BaseUrl: { } baseUrl }) return null;
        var key = EffectiveApiKey(p);
        if (key is null) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/models");
            if (!string.IsNullOrWhiteSpace(p.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", p.ApiKey);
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

    private async Task<int?> AnthropicWindowAsync(ResolvedProvider p, string model, CancellationToken ct)
    {
        if (p.KeyUnreadable || string.IsNullOrWhiteSpace(p.ApiKey)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            using var request = AnthropicEndpoint.ModelsRequest(p.BaseUrl, p.ApiKey);
            using var response = await (http ?? SharedHttp).SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return AnthropicEndpoint.DefaultWindowFor(model);
            return AnthropicEndpoint.ReadWindow(await response.Content.ReadAsStringAsync(timeout.Token), model);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return AnthropicEndpoint.DefaultWindowFor(model);
        }
    }

    private async Task<int?> GeminiWindowAsync(ResolvedProvider p, string model, CancellationToken ct)
    {
        if (p.KeyUnreadable || string.IsNullOrWhiteSpace(p.ApiKey)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            var client = GeminiEndpoint.CreateClient(p.ApiKey, p.BaseUrl, http);
            var info = await client.Models.GetAsync(GeminiEndpoint.NormalizeModelId(model), cancellationToken: timeout.Token);
            return info.InputTokenLimit is > 0 ? info.InputTokenLimit : GeminiEndpoint.DefaultWindowFor(model);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return GeminiEndpoint.DefaultWindowFor(model);
        }
    }

    public async Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct)
    {
        var p = await directory.FindAsync(provider, ct);
        if (IsChatGpt(p))
        {
            try
            {
                return new ProviderModels((await ChatGptModelsAsync(p!, ct, rethrow: true)).Select(m => m.Slug).Order(StringComparer.Ordinal).ToList());
            }
            catch (ProviderException e)
            {
                return new ProviderModels(null, e.Message); // fixed copy (sign-in lost, or the listing failed), never a token
            }
        }
        if (p is { Kind: ProviderKinds.Anthropic }) return await AnthropicModelsAsync(p, ct);
        if (p is { Kind: ProviderKinds.Gemini }) return await GeminiModelsAsync(p, ct);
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

    private async Task<ProviderModels> AnthropicModelsAsync(ResolvedProvider p, CancellationToken ct)
    {
        if (p.KeyUnreadable) return new ProviderModels(null, ProviderDirectory.UnreadableKey(p.Name));
        if (string.IsNullOrWhiteSpace(p.ApiKey)) return new ProviderModels(null, $"Provider '{p.Name}' has no ApiKey.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            using var request = AnthropicEndpoint.ModelsRequest(p.BaseUrl, p.ApiKey);
            using var response = await (http ?? SharedHttp).SendAsync(request, timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var detail = $"HTTP {(int)response.StatusCode}: {AnthropicErrorMessage(body) ?? response.ReasonPhrase ?? "Model listing failed."}";
                return new ProviderModels(null, ProviderErrors.Scrub(detail, p.ApiKey));
            }
            return new ProviderModels(AnthropicEndpoint.ReadModels(body));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProviderModels(null, $"The provider didn't answer within {ListTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new ProviderModels(null, ProviderErrors.Scrub(ProviderErrors.Describe(e), p.ApiKey));
        }
    }

    private async Task<ProviderModels> GeminiModelsAsync(ResolvedProvider p, CancellationToken ct)
    {
        if (p.KeyUnreadable) return new ProviderModels(null, ProviderDirectory.UnreadableKey(p.Name));
        if (string.IsNullOrWhiteSpace(p.ApiKey)) return new ProviderModels(null, $"Provider '{p.Name}' has no ApiKey.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            var client = GeminiEndpoint.CreateClient(p.ApiKey, p.BaseUrl, http);
            var ids = new List<string>();
            var pager = await client.Models.ListAsync(new Google.GenAI.Types.ListModelsConfig { PageSize = 100 }, timeout.Token);
            var pages = 0;
            while (pages < 5)
            {
                pages++;
                foreach (var m in pager.CurrentPage)
                {
                    if (string.IsNullOrWhiteSpace(m.Name)) continue;
                    if (m.SupportedActions is { Count: > 0 } actions
                        && !actions.Any(a => string.Equals(a, "generateContent", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    var id = GeminiEndpoint.NormalizeModelId(m.Name);
                    if (id.Length > 0) ids.Add(id);
                }
                if (!pager.HasMorePages || !await pager.NextPageAsync()) break;
            }
            return new ProviderModels(ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProviderModels(null, $"The provider didn't answer within {ListTimeout.TotalSeconds:0} seconds.");
        }
        catch (Google.GenAI.ApiException e)
        {
            var detail = e.StatusCode > 0 ? $"HTTP {e.StatusCode}: {e.Message}" : e.Message;
            return new ProviderModels(null, ProviderErrors.Scrub(detail, p.ApiKey));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new ProviderModels(null, ProviderErrors.Scrub(ProviderErrors.Describe(e), p.ApiKey));
        }
    }

    private static string? AnthropicErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            if (doc.RootElement.TryGetProperty("error", out var err)
                && err.ValueKind == System.Text.Json.JsonValueKind.Object
                && err.TryGetProperty("message", out var msg)
                && msg.ValueKind == System.Text.Json.JsonValueKind.String)
                return msg.GetString();
            return doc.RootElement.TryGetProperty("message", out var top) && top.ValueKind == System.Text.Json.JsonValueKind.String
                ? top.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private const string LocalPlaceholderApiKey = "local";

    private static string? EffectiveApiKey(ResolvedProvider p)
    {
        if (!string.IsNullOrWhiteSpace(p.ApiKey)) return p.ApiKey;
        return p.Kind == ProviderKinds.OpenAiCompatible && LocalProviderDiscovery.IsAllowedLocalProviderUrl(p.BaseUrl)
            ? LocalPlaceholderApiKey
            : null;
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
        return (new ApiKeyCredential(EffectiveApiKey(p) ?? throw Unusable($"Provider '{p.Name}' has no ApiKey.")), options);
    }

    public async Task<bool> HasProviderAsync(string provider, CancellationToken ct)
    {
        var p = await directory.FindAsync(provider, ct);
        return p is { Kind: ProviderKinds.OpenAiCompatible or ProviderKinds.Echo or ProviderKinds.Anthropic or ProviderKinds.Gemini } || IsChatGpt(p);
    }

    /// <summary>A ChatGPT account is only ever one an admin linked in the app: a configured entry of that kind is unsupported.</summary>
    private bool IsChatGpt(ResolvedProvider? p) =>
        accounts is not null && p is { Kind: ProviderKinds.ChatGptAccount, Source: ProviderDirectory.FromStore };

    private static readonly string ListingFailed = "The ChatGPT account's models couldn't be listed.";

    /// <summary>
    /// The account's listed models with their windows (<c>context_window</c> times <c>effective_context_window_percent</c>,
    /// absent counting as 100). Every failure is an empty list, or with <paramref name="rethrow"/> a <see cref="ProviderException"/>
    /// with fixed copy; the caller's own cancellation is rethrown as it is. Nothing from a failure is kept or logged.
    /// </summary>
    private async Task<IReadOnlyList<(string Slug, int? Window)>> ChatGptModelsAsync(ResolvedProvider p, CancellationToken ct, bool rethrow = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            var credential = await accounts!.CredentialAsync(p.Name, null, timeout.Token);
            using var request = ChatGptEndpoint.ModelsRequest(credential);
            using var response = await (http ?? SharedHttp).SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new ProviderException(ListingFailed, ErrorDecision.Fail, (int)response.StatusCode);
            return ChatGptEndpoint.ReadModels(await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ProviderException) when (rethrow)
        {
            throw;
        }
        catch (Exception) when (rethrow)
        {
            throw new ProviderException(ListingFailed, ErrorDecision.Fail, null);
        }
        catch (Exception)
        {
            return [];
        }
    }

    public async Task<IChatClient> CreateAsync(AgentDefinition agent, CancellationToken ct)
    {
        var p = await directory.FindAsync(agent.Provider, ct)
            ?? throw Unusable($"Provider '{agent.Provider}' is not configured.");

        return p.Kind switch
        {
            ProviderKinds.Echo => new ScrubbingChatClient(new EchoChatClient(), null),
            ProviderKinds.OpenAiCompatible => Chat(agent, p),
            ProviderKinds.Anthropic => AnthropicChat(agent, p),
            ProviderKinds.Gemini => GeminiChat(agent, p),
            ProviderKinds.ChatGptAccount when IsChatGpt(p) => new ScrubbingChatClient(new StreamingOnlyChatClient(
                new MultimodalContentChatClient(
                    new ChatGptChatClient(agent.Model, (failed, token) => accounts!.CredentialAsync(p.Name, failed, token), http),
                    supportsAudio: false)), null),
            _ => throw Unusable($"Provider '{agent.Provider}' has unsupported kind '{p.Kind}'."),
        };
    }

    private IChatClient AnthropicChat(AgentDefinition agent, ResolvedProvider p)
    {
        if (p.KeyUnreadable) throw Unusable(ProviderDirectory.UnreadableKey(p.Name));
        if (string.IsNullOrWhiteSpace(p.ApiKey)) throw Unusable($"Provider '{p.Name}' has no ApiKey.");
        try
        {
            return new ScrubbingChatClient(new AnthropicChatClient(agent.Model, p.ApiKey, p.BaseUrl, http), p.ApiKey);
        }
        catch (Exception e) when (e is not ProviderException)
        {
            throw Unusable(ProviderErrors.Scrub(ProviderErrors.Describe(e), p.ApiKey));
        }
    }

    private IChatClient GeminiChat(AgentDefinition agent, ResolvedProvider p)
    {
        if (p.KeyUnreadable) throw Unusable(ProviderDirectory.UnreadableKey(p.Name));
        if (string.IsNullOrWhiteSpace(p.ApiKey)) throw Unusable($"Provider '{p.Name}' has no ApiKey.");
        try
        {
            return new ScrubbingChatClient(new GeminiChatClient(agent.Model, p.ApiKey, p.BaseUrl, http), p.ApiKey);
        }
        catch (Exception e) when (e is not ProviderException)
        {
            throw Unusable(ProviderErrors.Scrub(ProviderErrors.Describe(e), p.ApiKey));
        }
    }

    private IChatClient Chat(AgentDefinition agent, ResolvedProvider p)
    {
        if (p.KeyUnreadable) throw Unusable(ProviderDirectory.UnreadableKey(p.Name));
        try
        {
            var (credential, options) = Connection(p);
            return new ScrubbingChatClient(
                new ReasoningReplayChatClient(
                    new MultimodalContentChatClient(
                        new OpenAI.Chat.ChatClient(agent.Model, credential, options).AsIChatClient(),
                        supportsAudio: true),
                    agent.Model),
                p.ApiKey);
        }
        catch (Exception e) when (e is not ProviderException)
        {
            // A malformed address or an empty key in configuration: the SDK's own error, scrubbed like any other.
            throw Unusable(ProviderErrors.Scrub(ProviderErrors.Describe(e), p.ApiKey));
        }
    }

    public async Task<ProviderTestResult> TestAsync(string kind, string? baseUrl, string? apiKey, CancellationToken ct)
    {
        if (string.Equals(kind, ProviderKinds.Echo, StringComparison.OrdinalIgnoreCase))
            return new ProviderTestResult(true, 1, null);

        if (string.Equals(kind, ProviderKinds.Anthropic, StringComparison.OrdinalIgnoreCase))
        {
            var probe = new ResolvedProvider("test", ProviderKinds.Anthropic, baseUrl, apiKey, "stored", !string.IsNullOrEmpty(apiKey), null, KeyUnreadable: false);
            var res = await AnthropicModelsAsync(probe, ct);
            return res.Error is null
                ? new ProviderTestResult(true, res.Models?.Count ?? 0, null)
                : new ProviderTestResult(false, 0, res.Error);
        }

        if (string.Equals(kind, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase))
        {
            var probe = new ResolvedProvider("test", ProviderKinds.Gemini, baseUrl, apiKey, "stored", !string.IsNullOrEmpty(apiKey), null, KeyUnreadable: false);
            var res = await GeminiModelsAsync(probe, ct);
            return res.Error is null
                ? new ProviderTestResult(true, res.Models?.Count ?? 0, null)
                : new ProviderTestResult(false, 0, res.Error);
        }

        if (!string.Equals(kind, ProviderKinds.OpenAiCompatible, StringComparison.OrdinalIgnoreCase))
            return new ProviderTestResult(false, 0, $"Unsupported provider kind '{kind}'.");

        if (string.IsNullOrWhiteSpace(baseUrl))
            return new ProviderTestResult(false, 0, "Base URL is required.");
        if (string.IsNullOrWhiteSpace(apiKey) && !LocalProviderDiscovery.IsAllowedLocalProviderUrl(baseUrl))
            return new ProviderTestResult(false, 0, "API key is required.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            var probe = new ResolvedProvider("test", ProviderKinds.OpenAiCompatible, baseUrl, string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
                "stored", !string.IsNullOrWhiteSpace(apiKey), null, KeyUnreadable: false);
            var (credential, options) = Connection(probe);
            var models = await new OpenAI.Models.OpenAIModelClient(credential, options).GetModelsAsync(timeout.Token);
            return new ProviderTestResult(true, models.Value.Count, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProviderTestResult(false, 0, $"The provider didn't answer within {ListTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new ProviderTestResult(false, 0, ProviderErrors.Scrub(ProviderErrors.Describe(e), apiKey));
        }
    }

    private static ProviderException Unusable(string message) => new(message, ErrorDecision.Fail, null);
}
