using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Marten;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging;

namespace Meshstead.Memories;

/// <summary>
/// Pure <see cref="HttpClient"/> implementation of <see cref="IExternalMemoryProvider"/> supporting
/// <see cref="ExternalMemoryProviderKind.Hindsight"/>, <see cref="ExternalMemoryProviderKind.Honcho"/>, and
/// <see cref="ExternalMemoryProviderKind.GenericHttp"/> with strict per-call timeouts and graceful fallback.
/// </summary>
public sealed class HttpExternalMemoryProvider : IExternalMemoryProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Func<Guid, CancellationToken, Task<ExternalMemoryConfig?>> _loadConfig;
    private readonly ISecretProtector _protector;
    private readonly Func<HttpClient> _createClient;
    private readonly TimeProvider _clock;
    private readonly ILogger<HttpExternalMemoryProvider> _logger;

    public HttpExternalMemoryProvider(
        IDocumentStore store,
        ISecretProtector protector,
        Func<HttpClient> createClient,
        TimeProvider clock,
        ILogger<HttpExternalMemoryProvider> logger)
        : this(
            async (orgId, ct) =>
            {
                await using var session = store.QuerySession();
                return await session.LoadAsync<ExternalMemoryConfig>(orgId, ct);
            },
            protector,
            createClient,
            clock,
            logger)
    {
    }

    internal HttpExternalMemoryProvider(
        Func<Guid, CancellationToken, Task<ExternalMemoryConfig?>> loadConfig,
        ISecretProtector protector,
        Func<HttpClient> createClient,
        TimeProvider clock,
        ILogger<HttpExternalMemoryProvider> logger)
    {
        _loadConfig = loadConfig;
        _protector = protector;
        _createClient = createClient;
        _clock = clock;
        _logger = logger;
    }

    public async Task<ExternalMemoryRecallResult> RecallAsync(ExternalMemoryRecallRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || string.IsNullOrWhiteSpace(request.ScopeKey))
            return ExternalMemoryRecallResult.NotConfigured;

        var config = await _loadConfig(request.OrgId, ct);
        if (!IsActive(config))
            return ExternalMemoryRecallResult.NotConfigured;

        var bankKey = ApplyBankPrefix(config!.BankPrefix, request.ScopeKey);
        var baseUrl = config.BaseUrl!.TrimEnd('/');
        var apiKey = UnprotectKey(config);

        var (path, payload) = config.ProviderKind switch
        {
            ExternalMemoryProviderKind.Hindsight => (
                $"{baseUrl}/v1/default/banks/{Uri.EscapeDataString(bankKey)}/memories/recall",
                (object)new { query = request.Query, budget = "mid", max_tokens = 2048 }),
            ExternalMemoryProviderKind.Honcho => (
                $"{baseUrl}/v1/workspaces/{Uri.EscapeDataString(bankKey)}/query",
                new { query = request.Query, limit = request.Limit }),
            ExternalMemoryProviderKind.GenericHttp => (
                $"{baseUrl}/recall",
                new { bankKey, orgId = request.OrgId, query = request.Query, limit = request.Limit }),
            _ => throw new InvalidOperationException($"Unsupported provider kind: {config.ProviderKind}")
        };

        using var timeoutCts = TimeoutTokenSource(config, ct);
        try
        {
            using var client = _createClient();
            using var msg = CreateRequest(HttpMethod.Post, path, apiKey, payload);
            using var response = await client.SendAsync(msg, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("External memory recall failed with status {StatusCode} for org {OrgId} ({Provider})",
                    (int)response.StatusCode, request.OrgId, config.ProviderKind);
                return ExternalMemoryRecallResult.Failed(config.Mode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
            var entries = ParseRecallEntries(doc.RootElement, request.Limit);
            return new ExternalMemoryRecallResult(Configured: true, Succeeded: true, config.Mode, entries);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("External memory recall timed out after {TimeoutSeconds}s for org {OrgId} ({Provider})",
                config.TimeoutSeconds, request.OrgId, config.ProviderKind);
            return ExternalMemoryRecallResult.Failed(config.Mode);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or UriFormatException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning("External memory recall error ({ErrorType}) for org {OrgId} ({Provider})",
                ex.GetType().Name, request.OrgId, config.ProviderKind);
            return ExternalMemoryRecallResult.Failed(config.Mode);
        }
    }

    public async Task<bool> RetainAsync(ExternalMemoryRetainRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Text) || string.IsNullOrWhiteSpace(request.ScopeKey))
            return false;

        var config = await _loadConfig(request.OrgId, ct);
        if (!IsActive(config))
            return false;

        var bankKey = ApplyBankPrefix(config!.BankPrefix, request.ScopeKey);
        var baseUrl = config.BaseUrl!.TrimEnd('/');
        var apiKey = UnprotectKey(config);
        var timestamp = (request.At ?? _clock.GetUtcNow()).ToString("O");

        var (path, payload) = config.ProviderKind switch
        {
            ExternalMemoryProviderKind.Hindsight => (
                $"{baseUrl}/v1/default/banks/{Uri.EscapeDataString(bankKey)}/memories",
                (object)new { items = new[] { new { content = request.Text, timestamp } } }),
            ExternalMemoryProviderKind.Honcho => (
                $"{baseUrl}/v1/workspaces/{Uri.EscapeDataString(bankKey)}/messages",
                new { content = request.Text, is_user = true, timestamp }),
            ExternalMemoryProviderKind.GenericHttp => (
                $"{baseUrl}/retain",
                new
                {
                    bankKey,
                    orgId = request.OrgId,
                    text = request.Text,
                    agentId = request.AgentId,
                    threadId = request.ThreadId,
                    timestamp,
                }),
            _ => throw new InvalidOperationException($"Unsupported provider kind: {config.ProviderKind}")
        };

        using var timeoutCts = TimeoutTokenSource(config, ct);
        try
        {
            using var client = _createClient();
            using var msg = CreateRequest(HttpMethod.Post, path, apiKey, payload);
            using var response = await client.SendAsync(msg, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("External memory retain failed with status {StatusCode} for org {OrgId} ({Provider})",
                    (int)response.StatusCode, request.OrgId, config.ProviderKind);
                return false;
            }
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("External memory retain timed out after {TimeoutSeconds}s for org {OrgId} ({Provider})",
                config.TimeoutSeconds, request.OrgId, config.ProviderKind);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or UriFormatException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning("External memory retain error ({ErrorType}) for org {OrgId} ({Provider})",
                ex.GetType().Name, request.OrgId, config.ProviderKind);
            return false;
        }
    }

    public async Task<ExternalMemoryHealthResult> CheckHealthAsync(ExternalMemoryConfig config, CancellationToken ct)
    {
        if (!IsActive(config))
            return new ExternalMemoryHealthResult(Configured: false, Reachable: false, StatusCode: null, LatencyMs: 0);

        var baseUrl = config.BaseUrl!.TrimEnd('/');
        var apiKey = UnprotectKey(config);
        var url = $"{baseUrl}/health";
        var sw = Stopwatch.StartNew();

        using var timeoutCts = TimeoutTokenSource(config, ct);
        try
        {
            using var client = _createClient();
            using var msg = CreateRequest(HttpMethod.Get, url, apiKey, body: null);
            using var response = await client.SendAsync(msg, timeoutCts.Token);
            sw.Stop();
            return new ExternalMemoryHealthResult(
                Configured: true,
                Reachable: response.IsSuccessStatusCode,
                StatusCode: (int)response.StatusCode,
                LatencyMs: sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            _logger.LogWarning("External memory health check timed out after {TimeoutSeconds}s for org {OrgId}",
                config.TimeoutSeconds, config.OrgId);
            return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: null, LatencyMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or UriFormatException or InvalidOperationException or FormatException)
        {
            sw.Stop();
            _logger.LogWarning("External memory health check failed ({ErrorType}) for org {OrgId}", ex.GetType().Name, config.OrgId);
            return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: null, LatencyMs: sw.ElapsedMilliseconds);
        }
    }

    internal static string ApplyBankPrefix(string? bankPrefix, string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(bankPrefix)) return scopeKey;
        var prefix = bankPrefix.Trim().Trim(':');
        if (prefix.Length == 0) return scopeKey;
        return scopeKey.StartsWith($"{prefix}:", StringComparison.Ordinal) ? scopeKey : $"{prefix}:{scopeKey}";
    }

    private static bool IsActive(ExternalMemoryConfig? config) =>
        config is not null
        && config.ProviderKind != ExternalMemoryProviderKind.None
        && !string.IsNullOrWhiteSpace(config.BaseUrl);

    private string? UnprotectKey(ExternalMemoryConfig config) =>
        !string.IsNullOrWhiteSpace(config.EncryptedApiKey) && _protector.TryUnprotect(config.EncryptedApiKey, out var key) && key.Length > 0
            ? key
            : null;

    private static CancellationTokenSource TimeoutTokenSource(ExternalMemoryConfig config, CancellationToken ct)
    {
        var seconds = Math.Clamp(config.TimeoutSeconds, ExternalMemoryConfig.MinTimeoutSeconds, ExternalMemoryConfig.MaxTimeoutSeconds);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? apiKey, object? body)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (body is not null)
            req.Content = JsonContent.Create(body, options: JsonOptions);
        return req;
    }

    private static IReadOnlyList<ExternalMemoryEntry> ParseRecallEntries(JsonElement root, int limit)
    {
        JsonElement arrayElement = default;
        if (root.ValueKind == JsonValueKind.Array)
        {
            arrayElement = root;
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (!root.TryGetProperty("results", out arrayElement)
                && !root.TryGetProperty("memories", out arrayElement)
                && !root.TryGetProperty("messages", out arrayElement))
            {
                return [];
            }
        }

        if (arrayElement.ValueKind != JsonValueKind.Array)
            return [];

        var entries = new List<ExternalMemoryEntry>();
        foreach (var item in arrayElement.EnumerateArray())
        {
            if (entries.Count >= limit) break;
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    entries.Add(new ExternalMemoryEntry(s.Trim()));
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object) continue;
            var text = TryGetString(item, "text") ?? TryGetString(item, "content");
            if (string.IsNullOrWhiteSpace(text)) continue;

            var id = TryGetString(item, "id");
            DateTimeOffset? at = null;
            var ts = TryGetString(item, "timestamp") ?? TryGetString(item, "at") ?? TryGetString(item, "occurred_start");
            if (ts is not null && DateTimeOffset.TryParse(ts, out var parsedAt))
                at = parsedAt;

            entries.Add(new ExternalMemoryEntry(text.Trim(), at, id));
        }
        return entries;
    }

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
