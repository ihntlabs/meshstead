using System.ClientModel;
using System.ClientModel.Primitives;
using Meshstead.Memories;
using OpenAI;
using OpenAI.Embeddings;

namespace Meshstead.Providers;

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
    private int _expectedDims;

    public async Task<EmbeddingBatch?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (!settings.Configured || texts.Count == 0) return null;

        ResolvedProvider? p;
        try
        {
            p = await directory.FindAsync(settings.Provider!, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        if (p is not { Kind: ProviderKinds.OpenAiCompatible, KeyUnreadable: false, BaseUrl: { Length: > 0 } baseUrl, ApiKey: { Length: > 0 } apiKey })
            return null;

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
            var client = new EmbeddingClient(settings.Model!, new ApiKeyCredential(apiKey), options);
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

        var prior = Interlocked.CompareExchange(ref _expectedDims, batchDims, 0);
        var expected = prior == 0 ? batchDims : prior;
        if (batchDims != expected) return null;

        return new EmbeddingBatch($"{settings.Provider}/{settings.Model}/{batchDims}", vectors);
    }
}
