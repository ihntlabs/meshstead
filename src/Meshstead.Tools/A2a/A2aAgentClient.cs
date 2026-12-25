using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;

namespace Meshstead.Tools.A2a;

/// <summary>
/// SSRF-hardened HTTP A2A v1.0 peer client implementing Agent Card discovery,
/// <c>message/stream</c> SSE streaming with <c>message/send</c> fallback, and best-effort <c>tasks/cancel</c>.
/// </summary>
public sealed class A2aAgentClient : IA2aAgentClient
{
    public const int MaxDiscoveryBytes = 256 * 1024;
    public const int MaxResponseBytes = 2 * 1024 * 1024;
    public const int MaxSseLineBytes = 128 * 1024;

    public static readonly TimeSpan DefaultDiscoveryTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultTurnTimeout = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan DefaultCancelTimeout = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> EmptyAllowHosts = new(StringComparer.Ordinal);

    private static readonly HashSet<string> BlockedMetadataHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "metadata.google.internal",
        "metadata.goog",
        "metadata.azure.com",
        "instance-data",
        "metadata",
    };

    private static readonly IPAddress[] MetadataAddresses =
    [
        IPAddress.Parse("169.254.169.254"),
        IPAddress.Parse("100.100.100.200"),
        IPAddress.Parse("168.63.129.16"),
        IPAddress.Parse("fd00:ec2::254"),
        IPAddress.Parse("fd00:ec2::23"),
        IPAddress.Parse("fd20:ce::254"),
        IPAddress.Parse("fd00:c1::a9fe:a9fe"),
    ];

    private static readonly HashSet<string> ForbiddenHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Content-Length",
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Upgrade",
        "TE",
        "Trailer",
    };

    private readonly IHostResolver _resolver;
    private readonly GuardFloor _floor;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> _dial;
    private readonly bool _allowLoopbackForTests;
    private readonly TimeSpan _discoveryTimeout;
    private readonly TimeSpan _turnTimeout;
    private readonly TimeSpan _cancelTimeout;

    /// <summary>Production constructor used by DI; loopback connections are unconditionally disabled.</summary>
    public A2aAgentClient(IHostResolver resolver, GuardFloor floor)
        : this(resolver, floor, GuardedConnector.DialAsync, allowLoopbackForTests: false, null, null, null)
    {
    }

    internal A2aAgentClient(
        IHostResolver resolver,
        GuardFloor floor,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? dial = null,
        bool allowLoopbackForTests = false,
        TimeSpan? discoveryTimeout = null,
        TimeSpan? turnTimeout = null,
        TimeSpan? cancelTimeout = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _floor = floor ?? throw new ArgumentNullException(nameof(floor));
        _dial = dial ?? GuardedConnector.DialAsync;
        _allowLoopbackForTests = allowLoopbackForTests;
        _discoveryTimeout = discoveryTimeout ?? DefaultDiscoveryTimeout;
        _turnTimeout = turnTimeout ?? DefaultTurnTimeout;
        _cancelTimeout = cancelTimeout ?? DefaultCancelTimeout;
    }

    private sealed class A2aResponseTooLargeException(string message) : Exception(message);

    private sealed record ValidatedTarget(
        Uri Uri,
        bool IsInternalHost,
        bool IsSelfHost,
        bool IsTestLoopback,
        IReadOnlyList<IPAddress> Addresses,
        IReadOnlyList<string> AddressStrings);

    public async Task<A2aDiscoveredCard> DiscoverAsync(A2aDiscoveryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_discoveryTimeout);
        var token = timeoutCts.Token;

        var hasAuth = HasToken(request.Auth);
        var validatedBase = await ValidateAndClassifyAsync(
            request.Url,
            request.AllowInternalNetwork,
            request.AllowSelfHost,
            hasAuth,
            token);

        var baseUrl = NormalizeBaseUrl(validatedBase.Uri);
        var primaryCardUrl = $"{baseUrl}/.well-known/agent-card.json";
        var fallbackCardUrl = $"{baseUrl}/.well-known/agent.json";

        var requiresPin = (validatedBase.IsInternalHost || validatedBase.IsSelfHost) && !validatedBase.IsTestLoopback;
        using var http = CreateHttpClient(
            requiresPin,
            request.AllowInternalNetwork && request.AllowSelfHost,
            requiresPin ? validatedBase.AddressStrings : null,
            validatedBase.Uri);

        string agentCardUrl = primaryCardUrl;
        string bodyJson;
        try
        {
            using var primaryResp = await SendGetAsync(http, primaryCardUrl, request.Auth, token);
            if (primaryResp.StatusCode == HttpStatusCode.NotFound)
            {
                agentCardUrl = fallbackCardUrl;
                using var fallbackResp = await SendGetAsync(http, fallbackCardUrl, request.Auth, token);
                EnsureSuccessNoRedirect(fallbackResp, fallbackCardUrl);
                bodyJson = await ReadBoundedUtf8Async(fallbackResp.Content, MaxDiscoveryBytes, token);
            }
            else
            {
                EnsureSuccessNoRedirect(primaryResp, primaryCardUrl);
                bodyJson = await ReadBoundedUtf8Async(primaryResp.Content, MaxDiscoveryBytes, token);
            }
        }
        catch (A2aResponseTooLargeException ex)
        {
            throw new A2aDiscoveryException(ex.Message, ex);
        }
        catch (HttpRequestException ex) when (ex.InnerException is FetchRefusedException refused)
        {
            throw new A2aDiscoveryException(refused.Message, refused);
        }
        catch (FetchRefusedException refused)
        {
            throw new A2aDiscoveryException(refused.Message, refused);
        }

        return await ParseAndValidateCardAsync(
            bodyJson,
            validatedBase,
            baseUrl,
            agentCardUrl,
            request.AllowInternalNetwork,
            request.AllowSelfHost,
            hasAuth,
            token);
    }

    public async Task<A2aTurnResult> SendTurnAsync(
        A2aTurnRequest request,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Config);
        ArgumentNullException.ThrowIfNull(onUpdate);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_turnTimeout);
        var token = timeoutCts.Token;

        var config = request.Config;
        var hasAuth = HasToken(request.Auth) || config.SecretBlobId is not null;

        ValidatedTarget validatedBase;
        ValidatedTarget validatedRpc;
        try
        {
            validatedBase = await ValidateAndClassifyAsync(config.BaseUrl, config.AllowInternalNetwork, config.AllowSelfHost, hasAuth, token);
            validatedRpc = await ValidateAndClassifyAsync(config.RpcEndpointUrl, config.AllowInternalNetwork, config.AllowSelfHost, hasAuth, token);
            EnforceSameOriginIfRequired(validatedBase.Uri, validatedRpc.Uri, config.AllowInternalNetwork, hasAuth);
        }
        catch (A2aDiscoveryException ex)
        {
            return new A2aTurnResult(false, "", request.ExistingContextId, null, "failed", "ssrf_refused", ex.Message);
        }

        var requiresPin = config.AllowInternalNetwork
            && (validatedRpc.IsInternalHost || validatedRpc.IsSelfHost)
            && !validatedRpc.IsTestLoopback;

        if (requiresPin && config.PinnedAddresses.Count == 0)
        {
            return new A2aTurnResult(
                false,
                "",
                request.ExistingContextId,
                null,
                "failed",
                "missing_pin",
                "Internal A2A peer has no pinned addresses. Re-discover the Agent Card.");
        }

        var promptText = BuildOutboundPrompt(request.PromptText, request.ExistingContextId, request.FallbackHistorySummary);
        var pinned = requiresPin ? config.PinnedAddresses : null;

        using var http = CreateHttpClient(requiresPin, config.AllowInternalNetwork && config.AllowSelfHost, pinned, validatedRpc.Uri);

        try
        {
            if (config.CachedStreamingSupported)
            {
                var streamResult = await SendStreamAsync(
                    http,
                    validatedRpc.Uri,
                    request.Auth,
                    request.ExistingContextId,
                    promptText,
                    onUpdate,
                    token);

                if (!streamResult.ShouldFallbackToSend)
                    return streamResult.Result;

                var fallbackResult = await SendSingleAsync(
                    http,
                    validatedRpc.Uri,
                    request.Auth,
                    request.ExistingContextId,
                    promptText,
                    onUpdate,
                    token);
                return fallbackResult with { UsedFallbackSend = true };
            }

            return await SendSingleAsync(
                http,
                validatedRpc.Uri,
                request.Auth,
                request.ExistingContextId,
                promptText,
                onUpdate,
                token);
        }
        catch (A2aResponseTooLargeException ex)
        {
            return new A2aTurnResult(false, "", request.ExistingContextId, null, "failed", "response_too_large", ex.Message);
        }
        catch (HttpRequestException ex) when (ex.InnerException is FetchRefusedException refused)
        {
            return new A2aTurnResult(false, "", request.ExistingContextId, null, "failed", "ssrf_refused", refused.Message);
        }
        catch (FetchRefusedException refused)
        {
            return new A2aTurnResult(false, "", request.ExistingContextId, null, "failed", "ssrf_refused", refused.Message);
        }
        catch (A2aDiscoveryException ex)
        {
            return new A2aTurnResult(false, "", request.ExistingContextId, null, "failed", "ssrf_refused", ex.Message);
        }
    }

    public async Task CancelTaskAsync(A2aAgentConfig config, string taskId, A2aAuthCredentials? auth, CancellationToken ct)
    {
        if (config is null || string.IsNullOrWhiteSpace(taskId)) return;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_cancelTimeout);
        var token = timeoutCts.Token;

        try
        {
            var hasAuth = HasToken(auth) || config.SecretBlobId is not null;
            var validatedBase = await ValidateAndClassifyAsync(config.BaseUrl, config.AllowInternalNetwork, config.AllowSelfHost, hasAuth, token);
            var validatedRpc = await ValidateAndClassifyAsync(config.RpcEndpointUrl, config.AllowInternalNetwork, config.AllowSelfHost, hasAuth, token);
            EnforceSameOriginIfRequired(validatedBase.Uri, validatedRpc.Uri, config.AllowInternalNetwork, hasAuth);

            var requiresPin = config.AllowInternalNetwork
                && (validatedRpc.IsInternalHost || validatedRpc.IsSelfHost)
                && !validatedRpc.IsTestLoopback;

            if (requiresPin && config.PinnedAddresses.Count == 0)
                return;

            var pinned = requiresPin ? config.PinnedAddresses : null;

            using var http = CreateHttpClient(requiresPin, config.AllowInternalNetwork && config.AllowSelfHost, pinned, validatedRpc.Uri);
            var payload = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = Guid.NewGuid().ToString("N"),
                method = "tasks/cancel",
                @params = new { id = taskId },
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, validatedRpc.Uri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            ApplyAuthHeader(req, auth);

            using var _ = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
        }
        catch
        {
            // Best-effort cancellation must never throw.
        }
    }

    private sealed record StreamOutcome(A2aTurnResult Result, bool ShouldFallbackToSend);

    private static async Task<StreamOutcome> SendStreamAsync(
        HttpClient http,
        Uri rpcUri,
        A2aAuthCredentials? auth,
        string? existingContextId,
        string promptText,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        var payload = BuildJsonRpcMessagePayload("message/stream", existingContextId, promptText);
        using var req = new HttpRequestMessage(HttpMethod.Post, rpcUri)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ApplyAuthHeader(req, auth);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (IsRedirect(resp.StatusCode))
            return new StreamOutcome(new A2aTurnResult(false, "", existingContextId, null, "failed", "redirect_refused", "A2A peer attempted an HTTP redirect, which is not allowed."), false);

        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await TryReadBoundedUtf8Async(resp.Content, 4096, ct);
            return new StreamOutcome(new A2aTurnResult(false, "", existingContextId, null, "failed", $"http_{(int)resp.StatusCode}", FormatHttpError(resp.StatusCode, errBody)), false);
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var json = await ReadBoundedUtf8Async(resp.Content, MaxResponseBytes, ct);
            if (IsMethodNotFoundJsonRpcError(json))
                return new StreamOutcome(new A2aTurnResult(false, "", existingContextId, null, null), ShouldFallbackToSend: true);

            var parsed = await ParseSingleJsonRpcResponseAsync(json, existingContextId, onUpdate, ct);
            return new StreamOutcome(parsed, ShouldFallbackToSend: false);
        }

        var acc = new TurnAccumulator(existingContextId);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var reader = new SseLineReader(stream, MaxSseLineBytes, MaxResponseBytes);
        var dataLines = new List<string>();

        while (true)
        {
            var line = await reader.ReadLineAsync(ct);

            if (line is null)
            {
                if (dataLines.Count > 0)
                {
                    var fallback = await DispatchSseDataAsync(string.Join('\n', dataLines), acc, onUpdate, ct);
                    dataLines.Clear();
                    if (fallback)
                        return new StreamOutcome(new A2aTurnResult(false, "", acc.ContextId, acc.TaskId, acc.TaskState), ShouldFallbackToSend: true);
                }
                break;
            }

            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    var fallback = await DispatchSseDataAsync(string.Join('\n', dataLines), acc, onUpdate, ct);
                    dataLines.Clear();
                    if (fallback)
                        return new StreamOutcome(new A2aTurnResult(false, "", acc.ContextId, acc.TaskId, acc.TaskState), ShouldFallbackToSend: true);
                    if (acc.FatalError is not null)
                        break;
                }
                continue;
            }

            if (line[0] == ':')
                continue;

            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                dataLines.Add(value);
            }
        }

        return new StreamOutcome(acc.ToResult(), ShouldFallbackToSend: false);
    }

    private static async Task<A2aTurnResult> SendSingleAsync(
        HttpClient http,
        Uri rpcUri,
        A2aAuthCredentials? auth,
        string? existingContextId,
        string promptText,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        var payload = BuildJsonRpcMessagePayload("message/send", existingContextId, promptText);
        using var req = new HttpRequestMessage(HttpMethod.Post, rpcUri)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ApplyAuthHeader(req, auth);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (IsRedirect(resp.StatusCode))
            return new A2aTurnResult(false, "", existingContextId, null, "failed", "redirect_refused", "A2A peer attempted an HTTP redirect, which is not allowed.");

        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await TryReadBoundedUtf8Async(resp.Content, 4096, ct);
            return new A2aTurnResult(false, "", existingContextId, null, "failed", $"http_{(int)resp.StatusCode}", FormatHttpError(resp.StatusCode, errBody));
        }

        var json = await ReadBoundedUtf8Async(resp.Content, MaxResponseBytes, ct);
        return await ParseSingleJsonRpcResponseAsync(json, existingContextId, onUpdate, ct);
    }

    private static async Task<bool> DispatchSseDataAsync(
        string data,
        TurnAccumulator acc,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        var trimmed = data.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "[DONE]", StringComparison.Ordinal))
            return false;

        using var doc = JsonDocument.Parse(trimmed);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
        {
            var code = TryGetInt(err, "code");
            if (code == -32601 && !acc.HasEmittedContent)
                return true;

            var codeStr = code?.ToString() ?? "rpc_error";
            var msg = TryGetString(err, "message") ?? "A2A peer returned an error.";
            acc.SetError(codeStr, msg);
            return false;
        }

        var target = root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.Object
            ? resultEl
            : root;

        await ProcessA2aPayloadAsync(target, acc, onUpdate, ct);
        return false;
    }

    private static async Task<A2aTurnResult> ParseSingleJsonRpcResponseAsync(
        string json,
        string? existingContextId,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return new A2aTurnResult(false, "", existingContextId, null, "failed", "invalid_response", "A2A peer returned an invalid JSON response.");

        var acc = new TurnAccumulator(existingContextId);
        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
        {
            var codeStr = TryGetInt(err, "code")?.ToString() ?? "rpc_error";
            var msg = TryGetString(err, "message") ?? "A2A peer returned an error.";
            acc.SetError(codeStr, msg);
            return acc.ToResult();
        }

        var target = root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.Object
            ? resultEl
            : root;

        await ProcessA2aPayloadAsync(target, acc, onUpdate, ct);
        return acc.ToResult();
    }

    private static async Task ProcessA2aPayloadAsync(
        JsonElement el,
        TurnAccumulator acc,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        // Unwrap optional A2A v1.0 envelope fields if present.
        if (el.TryGetProperty("statusUpdate", out var su) && su.ValueKind == JsonValueKind.Object)
        {
            await ProcessStatusUpdateAsync(su, acc, onUpdate, ct);
            return;
        }
        if (el.TryGetProperty("artifactUpdate", out var au) && au.ValueKind == JsonValueKind.Object)
        {
            await ProcessArtifactUpdateAsync(au, acc, onUpdate, ct);
            return;
        }
        if (el.TryGetProperty("task", out var tk) && tk.ValueKind == JsonValueKind.Object)
        {
            await ProcessTaskAsync(tk, acc, onUpdate, ct);
            return;
        }
        if (el.TryGetProperty("message", out var mg) && mg.ValueKind == JsonValueKind.Object && !el.TryGetProperty("status", out _))
        {
            await ProcessMessageAsync(mg, acc, onUpdate, ct);
            return;
        }

        var kind = TryGetString(el, "kind") ?? TryGetString(el, "type");
        switch (kind?.ToLowerInvariant())
        {
            case "status-update":
                await ProcessStatusUpdateAsync(el, acc, onUpdate, ct);
                break;
            case "artifact-update":
                await ProcessArtifactUpdateAsync(el, acc, onUpdate, ct);
                break;
            case "message":
                await ProcessMessageAsync(el, acc, onUpdate, ct);
                break;
            case "task":
                await ProcessTaskAsync(el, acc, onUpdate, ct);
                break;
            default:
                if (el.TryGetProperty("artifact", out _))
                    await ProcessArtifactUpdateAsync(el, acc, onUpdate, ct);
                else if (el.TryGetProperty("status", out _))
                    await ProcessTaskAsync(el, acc, onUpdate, ct);
                else if (el.TryGetProperty("parts", out _))
                    await ProcessMessageAsync(el, acc, onUpdate, ct);
                break;
        }
    }

    private static async Task ProcessStatusUpdateAsync(
        JsonElement el,
        TurnAccumulator acc,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        var taskId = TryGetString(el, "taskId") ?? TryGetString(el, "id");
        var contextId = TryGetString(el, "contextId");
        var isFinal = TryGetBool(el, "final");

        if (acc.UpdateContext(contextId, taskId))
            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.ContextUpdated, ContextId: acc.ContextId, TaskId: acc.TaskId, IsFinal: isFinal), ct);

        if (el.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            var state = TryGetString(status, "state");
            if (!string.IsNullOrWhiteSpace(state))
                acc.TaskState = state;

            string? statusText = null;
            if (status.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                statusText = ExtractPartsText(msg);

            if (!string.IsNullOrEmpty(statusText))
                acc.RecordStatusText(statusText);

            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.StatusUpdate, Text: statusText, ContextId: acc.ContextId, TaskId: acc.TaskId, TaskState: acc.TaskState, IsFinal: isFinal), ct);

            if (IsFailedState(state))
                acc.SetError("task_failed", statusText ?? $"A2A task ended with state '{state}'.");
            else if (IsCancelledState(state))
                acc.SetError("cancelled", statusText ?? "A2A task was cancelled.");
        }
    }

    private static async Task ProcessArtifactUpdateAsync(
        JsonElement el,
        TurnAccumulator acc,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        var taskId = TryGetString(el, "taskId") ?? TryGetString(el, "id");
        var contextId = TryGetString(el, "contextId");
        var append = TryGetBool(el, "append");

        if (acc.UpdateContext(contextId, taskId))
            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.ContextUpdated, ContextId: acc.ContextId, TaskId: acc.TaskId), ct);

        if (!el.TryGetProperty("artifact", out var artifact) || artifact.ValueKind != JsonValueKind.Object)
            return;

        var artifactId = TryGetString(artifact, "artifactId") ?? TryGetString(artifact, "id") ?? "default";
        var text = ExtractPartsText(artifact);
        if (string.IsNullOrEmpty(text))
            return;

        var delta = acc.RecordArtifact(artifactId, text, append);
        if (!string.IsNullOrEmpty(delta))
            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.ArtifactUpdate, Text: delta, ContextId: acc.ContextId, TaskId: acc.TaskId, TaskState: acc.TaskState), ct);
    }

    private static async Task ProcessMessageAsync(
        JsonElement el,
        TurnAccumulator acc,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        var taskId = TryGetString(el, "taskId");
        var contextId = TryGetString(el, "contextId");

        if (acc.UpdateContext(contextId, taskId))
            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.ContextUpdated, ContextId: acc.ContextId, TaskId: acc.TaskId), ct);

        var text = ExtractPartsText(el);
        if (!string.IsNullOrEmpty(text))
        {
            acc.RecordMessageText(text);
            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.TextDelta, Text: text, ContextId: acc.ContextId, TaskId: acc.TaskId, TaskState: acc.TaskState), ct);
        }
    }

    private static async Task ProcessTaskAsync(
        JsonElement el,
        TurnAccumulator acc,
        Func<A2aTurnUpdate, CancellationToken, ValueTask> onUpdate,
        CancellationToken ct)
    {
        var taskId = TryGetString(el, "id") ?? TryGetString(el, "taskId");
        var contextId = TryGetString(el, "contextId");

        if (acc.UpdateContext(contextId, taskId))
            await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.ContextUpdated, ContextId: acc.ContextId, TaskId: acc.TaskId), ct);

        string? state = null;
        string? statusText = null;
        if (el.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            state = TryGetString(status, "state");
            if (!string.IsNullOrWhiteSpace(state))
                acc.TaskState = state;

            if (status.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                statusText = ExtractPartsText(msg);

            if (!string.IsNullOrEmpty(statusText))
                acc.RecordStatusText(statusText);
        }

        if (el.TryGetProperty("artifacts", out var artifacts) && artifacts.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var artifact in artifacts.EnumerateArray())
            {
                if (artifact.ValueKind != JsonValueKind.Object) continue;
                var artifactId = TryGetString(artifact, "artifactId") ?? TryGetString(artifact, "id") ?? $"artifact-{idx}";
                idx++;
                var text = ExtractPartsText(artifact);
                if (string.IsNullOrEmpty(text)) continue;

                var delta = acc.RecordArtifact(artifactId, text, append: false);
                if (!string.IsNullOrEmpty(delta))
                    await onUpdate(new A2aTurnUpdate(A2aTurnUpdateKind.ArtifactUpdate, Text: delta, ContextId: acc.ContextId, TaskId: acc.TaskId, TaskState: acc.TaskState), ct);
            }
        }

        if (IsFailedState(state))
            acc.SetError("task_failed", statusText ?? $"A2A task ended with state '{state}'.");
        else if (IsCancelledState(state))
            acc.SetError("cancelled", statusText ?? "A2A task was cancelled.");
    }

    private sealed class TurnAccumulator(string? initialContextId)
    {
        private readonly List<string> _artifactOrder = [];
        private readonly Dictionary<string, StringBuilder> _artifacts = new(StringComparer.Ordinal);
        private readonly StringBuilder _messageText = new();
        private string? _statusText;
        private string? _errorCode;

        public string? ContextId { get; private set; } = initialContextId;
        public string? TaskId { get; private set; }
        public string? TaskState { get; set; }
        public string? FatalError { get; private set; }
        public bool HasEmittedContent => _artifacts.Count > 0 || _messageText.Length > 0;

        public bool UpdateContext(string? contextId, string? taskId)
        {
            var changed = false;
            if (!string.IsNullOrWhiteSpace(contextId) && !string.Equals(ContextId, contextId, StringComparison.Ordinal))
            {
                ContextId = contextId;
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(taskId) && !string.Equals(TaskId, taskId, StringComparison.Ordinal))
            {
                TaskId = taskId;
                changed = true;
            }
            return changed;
        }

        public string RecordArtifact(string artifactId, string text, bool append)
        {
            if (!_artifacts.TryGetValue(artifactId, out var sb))
            {
                sb = new StringBuilder();
                _artifacts[artifactId] = sb;
                _artifactOrder.Add(artifactId);
            }

            if (append)
            {
                sb.Append(text);
                return text;
            }

            var current = sb.ToString();
            if (string.Equals(current, text, StringComparison.Ordinal))
                return "";

            if (text.StartsWith(current, StringComparison.Ordinal))
            {
                var suffix = text[current.Length..];
                sb.Append(suffix);
                return suffix;
            }

            sb.Clear();
            sb.Append(text);
            return text;
        }

        public void RecordMessageText(string text) => _messageText.Append(text);

        public void RecordStatusText(string text) => _statusText = text;

        public void SetError(string code, string message)
        {
            _errorCode = code;
            FatalError = message;
        }

        public A2aTurnResult ToResult()
        {
            if (FatalError is not null)
                return new A2aTurnResult(false, "", ContextId, TaskId, TaskState, _errorCode, FatalError);

            string finalText;
            if (_artifactOrder.Count > 0)
            {
                var combined = new StringBuilder();
                foreach (var id in _artifactOrder)
                    combined.Append(_artifacts[id]);
                finalText = combined.ToString();
            }
            else if (_messageText.Length > 0)
            {
                finalText = _messageText.ToString();
            }
            else
            {
                finalText = _statusText ?? "";
            }

            return new A2aTurnResult(true, finalText, ContextId, TaskId, TaskState ?? "completed");
        }
    }

    private async Task<A2aDiscoveredCard> ParseAndValidateCardAsync(
        string json,
        ValidatedTarget validatedBase,
        string baseUrl,
        string agentCardUrl,
        bool allowInternalNetwork,
        bool allowSelfHost,
        bool hasAuth,
        CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new A2aDiscoveryException("Agent Card response was not valid JSON.", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new A2aDiscoveryException("Agent Card response must be a JSON object.");

            var name = TryGetString(root, "name")?.Trim();
            if (string.IsNullOrEmpty(name))
                name = validatedBase.Uri.Host;

            var description = TryGetString(root, "description")?.Trim();
            if (string.IsNullOrEmpty(description)) description = null;

            var protocolVersion = TryGetString(root, "protocolVersion")?.Trim()
                ?? TryGetString(root, "version")?.Trim();
            if (string.IsNullOrEmpty(protocolVersion)) protocolVersion = null;

            var streamingSupported = false;
            if (root.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Object)
                streamingSupported = TryGetBool(caps, "streaming");

            var skills = new List<A2aSkillSummary>();
            if (root.TryGetProperty("skills", out var skillsEl) && skillsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in skillsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = TryGetString(item, "id")?.Trim();
                    var skillName = TryGetString(item, "name")?.Trim();
                    if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(skillName)) continue;
                    id ??= skillName!;
                    skillName ??= id;
                    var skillDesc = TryGetString(item, "description")?.Trim();
                    skills.Add(new A2aSkillSummary(id, skillName, string.IsNullOrEmpty(skillDesc) ? null : skillDesc));
                }
            }

            var rawRpcUrl = TryGetString(root, "url")?.Trim();
            if (string.IsNullOrEmpty(rawRpcUrl))
                rawRpcUrl = baseUrl;
            else if (rawRpcUrl.StartsWith('/') && Uri.TryCreate(validatedBase.Uri, rawRpcUrl, out var relative))
                rawRpcUrl = relative.ToString();

            var validatedRpc = await ValidateAndClassifyAsync(rawRpcUrl, allowInternalNetwork, allowSelfHost, hasAuth, ct);
            EnforceSameOriginIfRequired(validatedBase.Uri, validatedRpc.Uri, allowInternalNetwork, hasAuth);

            return new A2aDiscoveredCard(
                BaseUrl: baseUrl,
                RpcEndpointUrl: validatedRpc.Uri.ToString().TrimEnd('/'),
                AgentCardUrl: agentCardUrl,
                Name: name,
                Description: description,
                ProtocolVersion: protocolVersion,
                StreamingSupported: streamingSupported,
                IsInternalHost: validatedBase.IsInternalHost || validatedRpc.IsInternalHost,
                ResolvedAddresses: validatedRpc.AddressStrings,
                Skills: skills);
        }
    }

    private async Task<ValidatedTarget> ValidateAndClassifyAsync(
        string? rawUrl,
        bool allowInternalNetwork,
        bool allowSelfHost,
        bool hasAuth,
        CancellationToken ct)
    {
        var guardUri = ParseAndValidateSyntax(rawUrl);

        var host = guardUri.IdnHost.TrimEnd('.');
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await _resolver.ResolveAsync(host, ct);
            }
            catch (SocketException ex)
            {
                throw new A2aDiscoveryException($"Could not resolve host '{host}'.", ex);
            }
        }

        if (addresses.Length == 0)
            throw new A2aDiscoveryException(Reach.Says(ReachRefusal.NoAddress, host, guardUri.Port));

        // Cloud metadata IPs and GuardFloor subnets are unconditionally refused even when allowLoopbackForTests is true.
        foreach (var addr in addresses)
        {
            var std = Reach.Standard(addr);
            if (MetadataAddresses.Contains(std) || IsInFloorSubnets(std, _floor))
                throw new A2aDiscoveryException(Reach.Says(ReachRefusal.Floor, host, guardUri.Port));
        }

        var isHttps = guardUri.Scheme == Uri.UriSchemeHttps;

        if (_allowLoopbackForTests && addresses.All(a => IPAddress.IsLoopback(Reach.Standard(a))))
        {
            var loopbackStrings = addresses.Select(a => Reach.Standard(a).ToString()).Distinct(StringComparer.Ordinal).ToList();
            return new ValidatedTarget(guardUri, IsInternalHost: false, IsSelfHost: false, IsTestLoopback: true, addresses, loopbackStrings);
        }

        // Loopback is unconditionally blocked outside tests.
        if (addresses.Any(a => IPAddress.IsLoopback(Reach.Standard(a))))
            throw new A2aDiscoveryException(Reach.Says(ReachRefusal.Floor, host, guardUri.Port));

        var effectiveAllowSelfHost = allowInternalNetwork && allowSelfHost;
        var isSelfHost = addresses.Any(a => _floor.IsHostAddress(Reach.Standard(a)));
        var verdict = Reach.Classify(isHttps, addresses, _floor, effectiveAllowSelfHost);
        switch (verdict)
        {
            case ReachVerdict.Public:
                if (!isHttps && (hasAuth || !allowInternalNetwork))
                    throw new A2aDiscoveryException(Reach.Says(ReachRefusal.HttpToPublic, host, guardUri.Port));
                var publicStrings = addresses.Select(a => Reach.Standard(a).ToString()).Distinct(StringComparer.Ordinal).ToList();
                return new ValidatedTarget(guardUri, IsInternalHost: false, IsSelfHost: isSelfHost, IsTestLoopback: false, addresses, publicStrings);

            case ReachVerdict.Internal internalVerdict:
                if (!allowInternalNetwork)
                    throw new A2aDiscoveryException($"Meshstead can't reach {host}:{guardUri.Port}: internal network addresses require 'Allow internal network'.");
                var internalStrings = internalVerdict.Addresses.Select(a => a.ToString()).Distinct(StringComparer.Ordinal).ToList();
                return new ValidatedTarget(guardUri, IsInternalHost: true, IsSelfHost: isSelfHost, IsTestLoopback: false, internalVerdict.Addresses, internalStrings);

            case ReachVerdict.Refused refused:
                throw new A2aDiscoveryException(Reach.Says(refused.Why, host, guardUri.Port));

            default:
                throw new A2aDiscoveryException($"Meshstead can't reach {host}:{guardUri.Port}.");
        }
    }

    private static Uri ParseAndValidateSyntax(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new A2aDiscoveryException("Enter an absolute http or https URL.");

        var trimmed = rawUrl.Trim();
        if (trimmed.Contains('@', StringComparison.Ordinal) || trimmed.Contains('#', StringComparison.Ordinal))
            throw new A2aDiscoveryException("URL must not contain credentials or a fragment.");
        if (trimmed.Contains('?', StringComparison.Ordinal))
            throw new A2aDiscoveryException("URL must not contain a query string.");

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new A2aDiscoveryException("Enter a valid absolute http or https URL.");
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];

        if (BlockedMetadataHosts.Contains(host)
            || host.EndsWith(".metadata.google.internal", StringComparison.OrdinalIgnoreCase))
        {
            throw new A2aDiscoveryException($"Meshstead can't reach {host}:{uri.Port}: cloud metadata addresses are not allowed.");
        }

        return uri;
    }

    private static void EnforceSameOriginIfRequired(Uri baseUri, Uri rpcUri, bool allowInternalNetwork, bool hasAuth)
    {
        if (!allowInternalNetwork && !hasAuth)
            return;

        if (OriginKey(baseUri) != OriginKey(rpcUri))
        {
            throw new A2aDiscoveryException(
                "Agent Card RPC endpoint origin must match the configured base URL origin when authentication or internal network access is enabled.");
        }
    }

    private static (string Scheme, string Host, int Port) OriginKey(Uri uri) =>
        (uri.Scheme.ToLowerInvariant(), GuardedConnector.NormaliseHost(uri.IdnHost) ?? uri.Host.ToLowerInvariant(), uri.Port);

    private HttpClient CreateHttpClient(
        bool requiresPin,
        bool allowSelfHost,
        IReadOnlyList<string>? pinnedAddresses,
        Uri targetUri)
    {
        var connector = new GuardedConnector(_resolver, EmptyAllowHosts, _dial, _floor);
        var pinnedIps = pinnedAddresses is null
            ? []
            : pinnedAddresses
                .Select(s => IPAddress.TryParse(s, out var ip) ? Reach.Standard(ip) : null)
                .OfType<IPAddress>()
                .ToList();

        var expectedHost = GuardedConnector.NormaliseHost(targetUri.IdnHost);
        var expectedPort = targetUri.Port;

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = async (context, token) =>
            {
                var connectHost = context.DnsEndPoint.Host;
                var connectPort = context.DnsEndPoint.Port;

                if (_allowLoopbackForTests)
                {
                    var ips = IPAddress.TryParse(connectHost, out var lit)
                        ? [lit]
                        : await _resolver.ResolveAsync(connectHost, token);

                    if (ips.Length > 0 && ips.All(a => IPAddress.IsLoopback(Reach.Standard(a)) && !IsInFloorSubnets(Reach.Standard(a), _floor)))
                    {
                        Exception? last = null;
                        foreach (var ip in ips)
                        {
                            try
                            {
                                return await _dial(new IPEndPoint(Reach.Standard(ip), connectPort), token);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                last = ex;
                            }
                        }
                        throw last!;
                    }
                }

                if (requiresPin && pinnedIps.Count > 0 && expectedHost is not null)
                {
                    var destination = new ApprovedDestination(expectedHost, expectedPort, pinnedIps, allowSelfHost);
                    return await connector.ConnectListedAsync(connectHost, connectPort, destination, token);
                }

                if (requiresPin && pinnedIps.Count == 0)
                    throw new FetchRefusedException($"{connectHost}:{connectPort} has no pinned addresses.", FetchRefusal.Local);

                return await connector.ConnectAsync(connectHost, connectPort, token, allowIpv6: true);
            },
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private static async Task<HttpResponseMessage> SendGetAsync(HttpClient http, string url, A2aAuthCredentials? auth, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ApplyAuthHeader(req, auth);
        return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static void EnsureSuccessNoRedirect(HttpResponseMessage resp, string url)
    {
        if (IsRedirect(resp.StatusCode))
            throw new A2aDiscoveryException($"A2A peer at {url} returned redirect {(int)resp.StatusCode}; redirects are not allowed.");
        if (!resp.IsSuccessStatusCode)
            throw new A2aDiscoveryException($"A2A discovery at {url} failed with HTTP {(int)resp.StatusCode}.");
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        (int)statusCode is >= 300 and <= 399;

    private static void ApplyAuthHeader(HttpRequestMessage request, A2aAuthCredentials? auth)
    {
        if (auth is null || string.IsNullOrEmpty(auth.Token))
            return;

        if (auth.Token.Contains('\r') || auth.Token.Contains('\n'))
            throw new A2aDiscoveryException("A2A auth token contains invalid header characters.");

        var scheme = A2aAuthSchemes.Normalize(auth.Scheme);
        switch (scheme)
        {
            case A2aAuthSchemes.None:
                return;
            case A2aAuthSchemes.Bearer:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
                break;
            case A2aAuthSchemes.ApiKey:
                var headerName = string.IsNullOrWhiteSpace(auth.HeaderName)
                    ? A2aAuthSchemes.DefaultApiKeyHeader
                    : auth.HeaderName.Trim();
                ValidateHeaderName(headerName);
                request.Headers.TryAddWithoutValidation(headerName, auth.Token);
                break;
        }
    }

    private static void ValidateHeaderName(string name)
    {
        if (ForbiddenHeaderNames.Contains(name))
            throw new A2aDiscoveryException($"Header '{name}' is not allowed for A2A API-key authentication.");

        foreach (var ch in name)
        {
            if (ch <= 32 || ch >= 127 || "()<>@,;:\\\"/[]?={}".Contains(ch, StringComparison.Ordinal))
                throw new A2aDiscoveryException($"Header name '{name}' contains invalid characters.");
        }
    }

    private static bool HasToken(A2aAuthCredentials? auth) =>
        auth is not null
        && !string.IsNullOrEmpty(auth.Token)
        && !string.Equals(auth.Scheme, A2aAuthSchemes.None, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeBaseUrl(Uri uri) =>
        uri.GetLeftPart(UriPartial.Path).TrimEnd('/');

    private static string BuildOutboundPrompt(string promptText, string? existingContextId, string? fallbackHistorySummary)
    {
        if (!string.IsNullOrWhiteSpace(existingContextId) || string.IsNullOrWhiteSpace(fallbackHistorySummary))
            return promptText;

        return $"Previous thread context:\n{fallbackHistorySummary}\n\nUser message:\n{promptText}";
    }

    private static string BuildJsonRpcMessagePayload(string method, string? contextId, string promptText)
    {
        var message = new Dictionary<string, object?>
        {
            ["role"] = "user",
            ["messageId"] = Guid.NewGuid().ToString("N"),
            ["parts"] = new[] { new { kind = "text", text = promptText } },
        };
        if (!string.IsNullOrWhiteSpace(contextId))
            message["contextId"] = contextId;

        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = Guid.NewGuid().ToString("N"),
            method,
            @params = new { message },
        });
    }

    private static string ExtractPartsText(JsonElement container)
    {
        if (!container.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
            return "";

        var sb = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) continue;
            var kind = TryGetString(part, "kind") ?? TryGetString(part, "type");
            if (kind is not null && !string.Equals(kind, "text", StringComparison.OrdinalIgnoreCase))
                continue;
            var text = TryGetString(part, "text");
            if (!string.IsNullOrEmpty(text))
                sb.Append(text);
        }
        return sb.ToString();
    }

    private static bool IsMethodNotFoundJsonRpcError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var err)
                && err.ValueKind == JsonValueKind.Object
                && TryGetInt(err, "code") == -32601;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsFailedState(string? state) =>
        state is not null && (string.Equals(state, "failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "rejected", StringComparison.OrdinalIgnoreCase));

    private static bool IsCancelledState(string? state) =>
        state is not null && (string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "cancelled", StringComparison.OrdinalIgnoreCase));

    private static async Task<string> ReadBoundedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } cl && cl > maxBytes)
            throw new A2aResponseTooLargeException($"A2A response exceeded the {maxBytes} byte limit.");

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new A2aResponseTooLargeException($"A2A response exceeded the {maxBytes} byte limit.");
            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task<string> TryReadBoundedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
    {
        try
        {
            return await ReadBoundedUtf8Async(content, maxBytes, ct);
        }
        catch
        {
            return "";
        }
    }

    private sealed class SseLineReader(Stream stream, int maxLineBytes, long maxTotalBytes)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _pos;
        private int _len;
        private long _totalBytes;

        public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
        {
            using var ms = new MemoryStream();
            var sawAnyByte = false;

            while (true)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct);
                    if (_len == 0)
                        return sawAnyByte ? Encoding.UTF8.GetString(ms.ToArray()) : null;
                }

                while (_pos < _len)
                {
                    var b = _buffer[_pos++];
                    sawAnyByte = true;
                    _totalBytes++;
                    if (_totalBytes > maxTotalBytes)
                        throw new A2aResponseTooLargeException($"A2A SSE stream exceeded the {maxTotalBytes} byte limit.");

                    if (b == (byte)'\n')
                        return Encoding.UTF8.GetString(ms.ToArray());
                    if (b == (byte)'\r')
                        continue;

                    if (ms.Length >= maxLineBytes)
                        throw new A2aResponseTooLargeException($"A2A SSE line exceeded the {maxLineBytes} byte limit.");
                    ms.WriteByte(b);
                }
            }
        }
    }

    private static bool IsInFloorSubnets(IPAddress address, GuardFloor floor)
    {
        var a = Reach.Standard(address);
        foreach (var (network, prefix) in floor.Subnets)
        {
            if (a.AddressFamily != network.AddressFamily) continue;
            var x = a.GetAddressBytes();
            var n = network.GetAddressBytes();
            var whole = Math.Min(prefix, x.Length * 8) / 8;
            if (!x.AsSpan(0, whole).SequenceEqual(n.AsSpan(0, whole))) continue;
            var rest = prefix - whole * 8;
            if (rest <= 0 || whole >= x.Length) return true;
            var mask = (byte)(0xFF << (8 - rest));
            if ((x[whole] & mask) == (n[whole] & mask)) return true;
        }
        return false;
    }

    private static string FormatHttpError(HttpStatusCode statusCode, string body) =>
        string.IsNullOrWhiteSpace(body)
            ? $"A2A peer returned HTTP {(int)statusCode}."
            : $"A2A peer returned HTTP {(int)statusCode}: {body.Trim()}";

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val) ? val : null;

    private static bool TryGetBool(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.True;
}
