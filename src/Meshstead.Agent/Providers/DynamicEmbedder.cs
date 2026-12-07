using Marten;
using Meshstead.Memories;

namespace Meshstead.Providers;

/// <summary>
/// Runtime <see cref="IEmbedder"/> that resolves the org's persisted <see cref="EmbeddingConfig"/> from Marten
/// (falling back to startup <see cref="EmbeddingSettings"/> when no DB override is stored).
/// </summary>
public sealed class DynamicEmbedder(
    IDocumentStore store,
    ProviderDirectory directory,
    EmbeddingSettings fallbackSettings,
    HttpClient? http = null,
    TimeProvider? clock = null) : IEmbedder, IEmbeddingCacheInvalidator
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly OpenAiEmbedder _inner = new(directory, fallbackSettings, http, clock);
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private EmbeddingConfig? _cached;
    private DateTimeOffset _cacheExpiresAt;
    private bool _hasCache;

    public void InvalidateCache()
    {
        _hasCache = false;
        _cached = null;
    }

    public async Task<EmbeddingStatus> ResolveStatusAsync(Guid orgId, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var config = await session.LoadAsync<EmbeddingConfig>(orgId, ct);
        return StatusFrom(config);
    }

    public Task<EmbeddingTestResult> TestAsync(string provider, string model, CancellationToken ct) =>
        _inner.TestAsync(provider, model, ct);

    public async Task<EmbeddingBatch?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (texts.Count == 0) return null;

        var config = await GetCachedConfigAsync(ct);
        var status = StatusFrom(config);
        if (!status.Enabled || string.IsNullOrWhiteSpace(status.Provider) || string.IsNullOrWhiteSpace(status.Model))
            return null;

        return await _inner.EmbedWithAsync(status.Provider, status.Model, texts, ct);
    }

    private EmbeddingStatus StatusFrom(EmbeddingConfig? config)
    {
        if (config is not null)
        {
            if (config.Disabled || string.IsNullOrWhiteSpace(config.Provider) || string.IsNullOrWhiteSpace(config.Model))
                return new EmbeddingStatus(false, config.Provider, config.Model, "off");
            return new EmbeddingStatus(true, config.Provider, config.Model, "stored");
        }

        return fallbackSettings.Configured
            ? new EmbeddingStatus(true, fallbackSettings.Provider, fallbackSettings.Model, "config")
            : new EmbeddingStatus(false, null, null, "off");
    }

    private async Task<EmbeddingConfig?> GetCachedConfigAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_hasCache && now < _cacheExpiresAt)
            return _cached;

        await _loadLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_hasCache && now < _cacheExpiresAt)
                return _cached;

            await using var session = store.QuerySession();
            _cached = await session.Query<EmbeddingConfig>().FirstOrDefaultAsync(ct);
            _cacheExpiresAt = now + CacheTtl;
            _hasCache = true;
            return _cached;
        }
        finally
        {
            _loadLock.Release();
        }
    }
}
