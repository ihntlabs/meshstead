using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Meshstead.Providers;

/// <summary>
/// HTTP client for Ollama's native management endpoints (<c>/api/tags</c>, <c>/api/pull</c>, <c>/api/delete</c>).
/// Enforces bounded buffering, pre-allocation NDJSON line caps, idle stream timeouts, and secret scrubbing.
/// </summary>
public sealed class OllamaHttpAdminClient : IOllamaAdminClient
{
    public const int MaxTagsResponseBytes = 1024 * 1024;
    public const int MaxErrorResponseBytes = 16 * 1024;
    public const int MaxNdjsonLineBytes = 16 * 1024;
    public const int MaxTrackedLayers = 256;
    public static readonly TimeSpan DefaultListTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultDeleteTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultStreamIdleTimeout = TimeSpan.FromMinutes(5);

    private const string NotOllamaMessage =
        "This provider did not respond to the Ollama model API (/api/tags). Only Ollama servers support pulling and removing models here.";

    private const string InvalidKeyHeaderMessage =
        "The provider API key contains invalid header characters.";

    private const string InvalidStreamMessage =
        "Ollama returned an invalid streaming response.";

    private readonly IOllamaTransport _transport;
    private readonly TimeSpan _listTimeout;
    private readonly TimeSpan _deleteTimeout;
    private readonly TimeSpan _streamIdleTimeout;

    public OllamaHttpAdminClient(IOllamaTransport transport)
        : this(transport, DefaultListTimeout, DefaultDeleteTimeout, DefaultStreamIdleTimeout)
    {
    }

    internal OllamaHttpAdminClient(
        IOllamaTransport transport,
        TimeSpan listTimeout,
        TimeSpan deleteTimeout,
        TimeSpan streamIdleTimeout)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        _listTimeout = listTimeout;
        _deleteTimeout = deleteTimeout;
        _streamIdleTimeout = streamIdleTimeout;
    }

    public async Task<OllamaCatalogResult> ListModelsAsync(Uri ollamaBaseUri, string? apiKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ollamaBaseUri);

        using var request = new HttpRequestMessage(HttpMethod.Get, OllamaEndpointUrl.BuildApiUri(ollamaBaseUri, "api/tags"));
        if (!TryAttachAuthHeader(request, apiKey))
            return new OllamaCatalogResult(OllamaCatalogStatus.Misconfigured, [], InvalidKeyHeaderMessage);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_listTimeout);

        try
        {
            var invoker = _transport.Create();
            using var response = await invoker.SendAsync(request, timeoutCts.Token);

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                return new OllamaCatalogResult(OllamaCatalogStatus.NotOllama, [], NotOllamaMessage);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new OllamaCatalogResult(
                    OllamaCatalogStatus.AuthFailed,
                    [],
                    $"Ollama refused authentication (HTTP {(int)response.StatusCode}). Check the provider's API key.");

            if (!response.IsSuccessStatusCode)
            {
                var detail = await TryReadOllamaErrorAsync(response.Content, timeoutCts.Token);
                var message = detail is not null
                    ? $"Ollama returned HTTP {(int)response.StatusCode}: {OllamaTextSanitizer.ScrubAndSanitizeError(detail, apiKey, 200)}"
                    : $"Ollama returned HTTP {(int)response.StatusCode}.";
                return new OllamaCatalogResult(OllamaCatalogStatus.Unreachable, [], message);
            }

            var (bytes, tooLarge) = await ReadBoundedAsync(response.Content, MaxTagsResponseBytes, timeoutCts.Token);
            if (tooLarge || bytes is null)
                return new OllamaCatalogResult(OllamaCatalogStatus.NotOllama, [], NotOllamaMessage);

            if (!TryParseTags(bytes, out var models))
                return new OllamaCatalogResult(OllamaCatalogStatus.NotOllama, [], NotOllamaMessage);

            return new OllamaCatalogResult(OllamaCatalogStatus.Ok, models);
        }
        catch (Exception ex) when (FindRefused(ex) is { } refused)
        {
            return new OllamaCatalogResult(
                OllamaCatalogStatus.Misconfigured,
                [],
                OllamaTextSanitizer.ScrubAndSanitizeError(refused.Message, apiKey));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new OllamaCatalogResult(
                OllamaCatalogStatus.Unreachable,
                [],
                "Ollama did not respond within 10 seconds.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            return new OllamaCatalogResult(
                OllamaCatalogStatus.Unreachable,
                [],
                "Could not connect to Ollama at this provider's address.");
        }
    }

    public async Task<OllamaPullResult> PullModelAsync(
        Uri ollamaBaseUri,
        string? apiKey,
        string canonicalModel,
        Func<OllamaPullProgressUpdate, CancellationToken, Task> onProgress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ollamaBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalModel);
        ArgumentNullException.ThrowIfNull(onProgress);

        var body = JsonSerializer.Serialize(new PullRequestBody(canonicalModel, Stream: true));
        using var request = new HttpRequestMessage(HttpMethod.Post, OllamaEndpointUrl.BuildApiUri(ollamaBaseUri, "api/pull"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        if (!TryAttachAuthHeader(request, apiKey))
            return new OllamaPullResult(false, InvalidKeyHeaderMessage);

        try
        {
            var invoker = _transport.Create();
            using var response = await invoker.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                var detail = await TryReadOllamaErrorAsync(response.Content, ct);
                var message = detail is not null
                    ? MapPullError(canonicalModel, detail, apiKey)
                    : $"Ollama returned HTTP {(int)response.StatusCode}.";
                return new OllamaPullResult(false, message);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await ReadPullStreamAsync(stream, canonicalModel, apiKey, onProgress, ct);
        }
        catch (OllamaStreamIdleTimeoutException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (FindRefused(ex) is { } refused)
        {
            return new OllamaPullResult(false, OllamaTextSanitizer.ScrubAndSanitizeError(refused.Message, apiKey));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            return new OllamaPullResult(false, "Lost connection to Ollama while pulling the model.");
        }
    }

    public async Task<OllamaDeleteResult> DeleteModelAsync(
        Uri ollamaBaseUri,
        string? apiKey,
        string submittedModel,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ollamaBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(submittedModel);

        var body = JsonSerializer.Serialize(new DeleteRequestBody(submittedModel));
        using var request = new HttpRequestMessage(HttpMethod.Delete, OllamaEndpointUrl.BuildApiUri(ollamaBaseUri, "api/delete"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        if (!TryAttachAuthHeader(request, apiKey))
            return new OllamaDeleteResult(OllamaDeleteOutcome.Failed, InvalidKeyHeaderMessage);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_deleteTimeout);

        try
        {
            var invoker = _transport.Create();
            using var response = await invoker.SendAsync(request, timeoutCts.Token);

            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent)
                return new OllamaDeleteResult(OllamaDeleteOutcome.Deleted);

            if (response.StatusCode == HttpStatusCode.NotFound)
                return new OllamaDeleteResult(OllamaDeleteOutcome.NotFound);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new OllamaDeleteResult(
                    OllamaDeleteOutcome.Failed,
                    $"Ollama refused authentication (HTTP {(int)response.StatusCode}). Check the provider's API key.");

            var detail = await TryReadOllamaErrorAsync(response.Content, timeoutCts.Token);
            var message = detail is not null
                ? $"Ollama returned HTTP {(int)response.StatusCode}: {OllamaTextSanitizer.ScrubAndSanitizeError(detail, apiKey, 200)}"
                : $"Ollama returned HTTP {(int)response.StatusCode}.";
            return new OllamaDeleteResult(OllamaDeleteOutcome.Failed, message);
        }
        catch (Exception ex) when (FindRefused(ex) is { } refused)
        {
            return new OllamaDeleteResult(
                OllamaDeleteOutcome.Failed,
                OllamaTextSanitizer.ScrubAndSanitizeError(refused.Message, apiKey));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new OllamaDeleteResult(
                OllamaDeleteOutcome.Failed,
                "Ollama did not respond within 30 seconds.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            return new OllamaDeleteResult(
                OllamaDeleteOutcome.Failed,
                "Could not connect to Ollama at this provider's address.");
        }
    }

    private async Task<OllamaPullResult> ReadPullStreamAsync(
        Stream stream,
        string canonicalModel,
        string? apiKey,
        Func<OllamaPullProgressUpdate, CancellationToken, Task> onProgress,
        CancellationToken ct)
    {
        var lineBuffer = new byte[MaxNdjsonLineBytes];
        var readBuffer = new byte[8192];
        var lineLength = 0;
        var layers = new Dictionary<string, (long Completed, long Total)>(StringComparer.Ordinal);
        var sawSuccess = false;

        while (true)
        {
            int bytesRead;
            using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idleCts.CancelAfter(_streamIdleTimeout);
                try
                {
                    bytesRead = await stream.ReadAsync(readBuffer, idleCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && idleCts.IsCancellationRequested)
                {
                    throw new OllamaStreamIdleTimeoutException();
                }
            }

            if (bytesRead == 0)
            {
                if (lineLength > 0)
                {
                    var finalResult = await ProcessLineAsync(
                        lineBuffer.AsMemory(0, lineLength), canonicalModel, apiKey, layers, onProgress, ct);
                    if (finalResult.Error is not null)
                        return finalResult.Error;
                    if (finalResult.IsSuccess)
                        sawSuccess = true;
                }

                break;
            }

            for (var i = 0; i < bytesRead; i++)
            {
                var b = readBuffer[i];
                if (b == (byte)'\n')
                {
                    var effectiveLen = lineLength;
                    if (effectiveLen > 0 && lineBuffer[effectiveLen - 1] == (byte)'\r')
                        effectiveLen--;

                    var lineResult = await ProcessLineAsync(
                        lineBuffer.AsMemory(0, effectiveLen), canonicalModel, apiKey, layers, onProgress, ct);
                    lineLength = 0;

                    if (lineResult.Error is not null)
                        return lineResult.Error;
                    if (lineResult.IsSuccess)
                        sawSuccess = true;
                }
                else
                {
                    if (lineLength >= MaxNdjsonLineBytes)
                        return new OllamaPullResult(false, InvalidStreamMessage);

                    lineBuffer[lineLength++] = b;
                }
            }
        }

        return sawSuccess
            ? new OllamaPullResult(true)
            : new OllamaPullResult(false, "Connection to Ollama closed before the model pull finished.");
    }

    private static async Task<(OllamaPullResult? Error, bool IsSuccess)> ProcessLineAsync(
        ReadOnlyMemory<byte> line,
        string canonicalModel,
        string? apiKey,
        Dictionary<string, (long Completed, long Total)> layers,
        Func<OllamaPullProgressUpdate, CancellationToken, Task> onProgress,
        CancellationToken ct)
    {
        if (IsAllAsciiWhitespace(line.Span))
            return (null, false);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return (new OllamaPullResult(false, InvalidStreamMessage), false);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (new OllamaPullResult(false, InvalidStreamMessage), false);

            if (TryGetNonEmptyString(root, "error", out var errorText))
                return (new OllamaPullResult(false, MapPullError(canonicalModel, errorText, apiKey)), false);

            var status = TryGetString(root, "status");
            var digestKey = OllamaTextSanitizer.SanitizeDigest(TryGetString(root, "digest"));
            var total = TryGetInt64(root, "total");
            var completed = TryGetInt64(root, "completed");

            long completedBytes = 0;
            long totalBytes = 0;
            int? percent = null;

            if (digestKey is not null && total is > 0)
            {
                if (layers.ContainsKey(digestKey) || layers.Count < MaxTrackedLayers)
                {
                    var clampedCompleted = Math.Clamp(completed ?? 0L, 0L, total.Value);
                    layers[digestKey] = (clampedCompleted, total.Value);
                }

                (completedBytes, totalBytes, percent) = ComputeTotals(layers);
            }
            else if (layers.Count > 0 && IsPostDownloadPhase(status))
            {
                (_, totalBytes, _) = ComputeTotals(layers);
                completedBytes = totalBytes;
                percent = 100;
            }
            else if (layers.Count > 0)
            {
                (completedBytes, totalBytes, percent) = ComputeTotals(layers);
            }

            var phase = OllamaTextSanitizer.SanitizePhase(status, apiKey);
            await onProgress(new OllamaPullProgressUpdate(phase, digestKey, completedBytes, totalBytes, percent), ct);

            var isSuccess = string.Equals(status?.Trim(), "success", StringComparison.OrdinalIgnoreCase);
            return (null, isSuccess);
        }
    }

    private static (long Completed, long Total, int? Percent) ComputeTotals(Dictionary<string, (long Completed, long Total)> layers)
    {
        long total = 0;
        long completed = 0;
        foreach (var layer in layers.Values)
        {
            total += layer.Total;
            completed += layer.Completed;
        }

        if (total <= 0)
            return (0, 0, null);

        var percent = (int)Int128.Clamp((Int128)completed * 100 / total, 0, 100);
        return (completed, total, percent);
    }

    private static bool IsPostDownloadPhase(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return false;

        var trimmed = status.Trim();
        return string.Equals(trimmed, "verifying sha256 digest", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "writing manifest", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "removing any unused layers", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "success", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseTags(byte[] bytes, out List<InstalledOllamaModel> models)
    {
        models = [];

        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty("models", out var modelsElement)
                || modelsElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var item in modelsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var name = OllamaTextSanitizer.SanitizeDetail(TryGetString(item, "name"), OllamaModelName.MaxModelLength);
                if (name is null)
                    name = OllamaTextSanitizer.SanitizeDetail(TryGetString(item, "model"), OllamaModelName.MaxModelLength);
                if (name is null)
                    continue;

                var size = Math.Max(0L, TryGetInt64(item, "size") ?? 0L);
                var digest = OllamaTextSanitizer.SanitizeDigest(TryGetString(item, "digest"));

                DateTimeOffset? modifiedAt = null;
                if (TryGetNonEmptyString(item, "modified_at", out var modifiedRaw)
                    && DateTimeOffset.TryParse(modifiedRaw, out var parsedDate))
                {
                    modifiedAt = parsedDate;
                }

                string? family = null;
                string? parameterSize = null;
                string? quantizationLevel = null;
                if (item.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
                {
                    family = OllamaTextSanitizer.SanitizeDetail(TryGetString(details, "family"), 40);
                    parameterSize = OllamaTextSanitizer.SanitizeDetail(TryGetString(details, "parameter_size"), 32);
                    quantizationLevel = OllamaTextSanitizer.SanitizeDetail(TryGetString(details, "quantization_level"), 32);
                }

                models.Add(new InstalledOllamaModel(
                    name,
                    size,
                    digest,
                    modifiedAt,
                    family,
                    parameterSize,
                    quantizationLevel));
            }

            models.Sort((a, b) => string.Compare(a.Model, b.Model, StringComparison.Ordinal));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string MapPullError(string canonicalModel, string rawError, string? apiKey)
    {
        var lower = rawError.ToLowerInvariant();
        if (lower.Contains("file does not exist", StringComparison.Ordinal)
            || (lower.Contains("manifest", StringComparison.Ordinal) && lower.Contains("not found", StringComparison.Ordinal)))
        {
            return $"Model '{canonicalModel}' was not found in the Ollama registry. Check the model name and tag.";
        }

        if (lower.Contains("no space left", StringComparison.Ordinal)
            || lower.Contains("insufficient space", StringComparison.Ordinal)
            || lower.Contains("disk full", StringComparison.Ordinal))
        {
            return $"Ollama ran out of disk space while downloading '{canonicalModel}'.";
        }

        if (lower.Contains("unauthorized", StringComparison.Ordinal)
            || lower.Contains("authentication", StringComparison.Ordinal))
        {
            return $"Ollama could not authenticate to pull '{canonicalModel}'.";
        }

        return $"Ollama reported an error: {OllamaTextSanitizer.ScrubAndSanitizeError(rawError, apiKey, 200)}";
    }

    private static async Task<string?> TryReadOllamaErrorAsync(HttpContent content, CancellationToken ct)
    {
        try
        {
            var (bytes, tooLarge) = await ReadBoundedAsync(content, MaxErrorResponseBytes, ct);
            if (tooLarge || bytes is null || bytes.Length == 0)
                return null;

            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            return TryGetNonEmptyString(doc.RootElement, "error", out var error) ? error : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<(byte[]? Bytes, bool TooLarge)> ReadBoundedAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
            return (null, true);

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                return (null, true);

            ms.Write(buffer, 0, read);
        }

        return (ms.ToArray(), false);
    }

    private static bool TryAttachAuthHeader(HttpRequestMessage request, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return true;

        var trimmed = apiKey.Trim();
        foreach (var c in trimmed)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
                return false;
        }

        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmed);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static OllamaConnectionRefusedException? FindRefused(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is OllamaConnectionRefusedException refused)
                return refused;
        }

        return null;
    }

    private static bool IsAllAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }

        return true;
    }

    private static string? TryGetString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool TryGetNonEmptyString(JsonElement obj, string property, out string value)
    {
        value = "";
        if (obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s))
            {
                value = s;
                return true;
            }
        }

        return false;
    }

    private static long? TryGetInt64(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var val)
            ? val
            : null;

    private sealed record PullRequestBody(
        [property: System.Text.Json.Serialization.JsonPropertyName("model")] string Model,
        [property: System.Text.Json.Serialization.JsonPropertyName("stream")] bool Stream);

    private sealed record DeleteRequestBody(
        [property: System.Text.Json.Serialization.JsonPropertyName("model")] string Model);
}
