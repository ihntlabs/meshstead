using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Diagnostics;
using Meshstead.Memories;
using OpenAI;
using OpenAI.Embeddings;

namespace Meshstead.Providers;

public sealed record EmbeddingTestResult(
    bool Ok,
    int? Dimensions,
    string? Key,
    long LatencyMs,
    string? Error);

/// <summary>
/// Optional OpenAI-compatible embedding client (<see cref="ProviderKinds.OpenAiCompatible"/> only). Returns
/// <see langword="null"/> on missing provider, key errors, 3-second timeout (even if the transport ignores
/// cancellation), non-finite/all-zero vectors, out-of-range/duplicate response indices, or dimension changes;
/// never throws except caller cancellation.
/// </summary>
public sealed class OpenAiEmbedder(
    ProviderDirectory directory,
    EmbeddingSettings settings,
    HttpClient? http = null,
    TimeProvider? clock = null) : IEmbedder
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly HttpClient SharedHttp = new();

    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, int> _expectedDimsByModel = new(StringComparer.Ordinal);

    public Task<EmbeddingBatch?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        !settings.Configured || texts.Count == 0
            ? Task.FromResult<EmbeddingBatch?>(null)
            : EmbedWithAsync(settings.Provider!, settings.Model!, texts, ct);

    internal async Task<EmbeddingBatch?> EmbedWithAsync(
        string provider,
        string model,
        IReadOnlyList<string> texts,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model) || texts.Count == 0)
            return null;

        ResolvedProvider? p;
        try
        {
            p = await directory.FindAsync(provider, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        if (p is not { Kind: ProviderKinds.OpenAiCompatible, KeyUnreadable: false, BaseUrl: { Length: > 0 } baseUrl })
            return null;

        var credentialKey = string.IsNullOrEmpty(p.ApiKey) ? "no-key" : p.ApiKey;

        using var timeout = new CancellationTokenSource(Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        Task<ClientResult<OpenAIEmbeddingCollection>> callTask;
        try
        {
            var options = new OpenAIClientOptions
            {
                Endpoint = new Uri(baseUrl),
                RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
                Transport = new HttpClientPipelineTransport(http ?? SharedHttp),
            };
            var client = new EmbeddingClient(model, new ApiKeyCredential(credentialKey), options);
            callTask = client.GenerateEmbeddingsAsync(texts, cancellationToken: linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Never propagate an SDK error that could hold the API key.
            return null;
        }

        var delayTask = Task.Delay(Timeout, _time, ct);
        var winner = await Task.WhenAny(callTask, delayTask);
        if (winner != callTask)
        {
            timeout.Cancel();
            // Observe any late exception on the abandoned task so it never surfaces as an UnobservedTaskException.
            _ = callTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return null;
        }

        OpenAIEmbeddingCollection generated;
        try
        {
            generated = (await callTask).Value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        if (generated.Count != texts.Count) return null;

        var vectors = new float[texts.Count][];
        var batchDims = 0;
        foreach (var item in generated)
        {
            if ((uint)item.Index >= (uint)texts.Count || vectors[item.Index] is not null)
                return null;

            var vec = item.ToFloats().ToArray();
            if (vec.Length == 0) return null;
            if (batchDims == 0) batchDims = vec.Length;
            else if (vec.Length != batchDims) return null;

            var anyNonZero = false;
            for (var j = 0; j < vec.Length; j++)
            {
                var v = vec[j];
                if (!float.IsFinite(v)) return null;
                if (v != 0f) anyNonZero = true;
            }
            if (!anyNonZero) return null;
            vectors[item.Index] = vec;
        }

        if (vectors.Any(v => v is null)) return null;

        var modelKey = $"{provider}/{model}";
        var expected = _expectedDimsByModel.GetOrAdd(modelKey, batchDims);
        if (batchDims != expected) return null;

        return new EmbeddingBatch($"{provider}/{model}/{batchDims}", vectors);
    }

    public async Task<EmbeddingTestResult> TestAsync(string provider, string model, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
            return new EmbeddingTestResult(false, null, null, 0, "Provider and model are required.");

        ResolvedProvider? p;
        try
        {
            p = await directory.FindAsync(provider, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, ProviderErrors.Describe(ex));
        }

        if (p is null)
            return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, $"Provider '{provider}' was not found.");
        if (!string.Equals(p.Kind, ProviderKinds.OpenAiCompatible, StringComparison.Ordinal))
            return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, $"Provider '{provider}' is not an OpenAI-compatible provider.");
        if (p.KeyUnreadable)
            return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, ProviderDirectory.UnreadableKey(p.Name));
        if (string.IsNullOrWhiteSpace(p.BaseUrl))
            return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, $"Provider '{provider}' has no BaseUrl.");

        var credentialKey = string.IsNullOrEmpty(p.ApiKey) ? "no-key" : p.ApiKey;
        using var timeout = new CancellationTokenSource(Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            var options = new OpenAIClientOptions
            {
                Endpoint = new Uri(p.BaseUrl),
                RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
                Transport = new HttpClientPipelineTransport(http ?? SharedHttp),
            };
            var client = new EmbeddingClient(model, new ApiKeyCredential(credentialKey), options);
            var callTask = client.GenerateEmbeddingsAsync(["meshstead embedding health check"], cancellationToken: linked.Token);
            var delayTask = Task.Delay(Timeout, _time, ct);
            var winner = await Task.WhenAny(callTask, delayTask);
            if (winner != callTask)
            {
                timeout.Cancel();
                _ = callTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, "Embedding request timed out after 3 seconds.");
            }

            var generated = (await callTask).Value;
            if (generated.Count != 1)
                return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, "Embedding endpoint returned an unexpected vector count.");

            var vec = generated[0].ToFloats().ToArray();
            if (vec.Length == 0 || vec.All(v => v == 0f) || vec.Any(v => !float.IsFinite(v)))
                return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, "Embedding endpoint returned an empty or invalid vector.");

            sw.Stop();
            return new EmbeddingTestResult(true, vec.Length, $"{provider}/{model}/{vec.Length}", sw.ElapsedMilliseconds, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var scrubbed = ProviderErrors.Scrub(ProviderErrors.Describe(ex), p.ApiKey);
            return new EmbeddingTestResult(false, null, null, sw.ElapsedMilliseconds, scrubbed);
        }
    }
}
