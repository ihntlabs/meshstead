using System.Collections.Concurrent;
using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;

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
    TimeProvider? clock = null,
    ISpendCapEnforcer? spendCaps = null) : IEmbedder, IEmbeddingCacheInvalidator
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly OpenAiEmbedder _inner = new(directory, fallbackSettings, http, clock);
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, (EmbeddingConfig? Config, DateTimeOffset ExpiresAt)> _cacheByOrg = new();

    private EmbeddingConfig? _cachedFallback;
    private DateTimeOffset _fallbackExpiresAt;
    private bool _hasFallbackCache;

    public void InvalidateCache()
    {
        _cacheByOrg.Clear();
        _hasFallbackCache = false;
        _cachedFallback = null;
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

        if (spendCaps is not null && config is { OrgId: var orgId } && orgId != Guid.Empty)
        {
            var resolved = await directory.FindAsync(status.Provider, ct);
            var verdict = await spendCaps.CheckAsync(orgId, null, status.Provider, status.Model, ct,
                providerKind: resolved?.Kind, providerBaseUrl: resolved?.BaseUrl);
            if (verdict.Blocked)
                return null;
        }

        return await _inner.EmbedWithAsync(status.Provider, status.Model, texts, ct);
    }

    public async Task<EmbeddingBatch?> EmbedAsync(Guid orgId, IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (texts.Count == 0) return null;

        var config = await GetCachedConfigAsync(orgId, ct);
        var status = StatusFrom(config);
        if (!status.Enabled || string.IsNullOrWhiteSpace(status.Provider) || string.IsNullOrWhiteSpace(status.Model))
            return null;

        if (spendCaps is not null && orgId != Guid.Empty)
        {
            var resolved = await directory.FindAsync(status.Provider, ct);
            var verdict = await spendCaps.CheckAsync(orgId, null, status.Provider, status.Model, ct,
                providerKind: resolved?.Kind, providerBaseUrl: resolved?.BaseUrl);
            if (verdict.Blocked)
                return null;
        }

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

    private async Task<EmbeddingConfig?> GetCachedConfigAsync(Guid orgId, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_cacheByOrg.TryGetValue(orgId, out var entry) && now < entry.ExpiresAt)
            return entry.Config;

        await _loadLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_cacheByOrg.TryGetValue(orgId, out entry) && now < entry.ExpiresAt)
                return entry.Config;

            await using var session = store.QuerySession();
            var config = await session.LoadAsync<EmbeddingConfig>(orgId, ct);
            _cacheByOrg[orgId] = (config, now + CacheTtl);
            return config;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private async Task<EmbeddingConfig?> GetCachedConfigAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_hasFallbackCache && now < _fallbackExpiresAt)
            return _cachedFallback;

        await _loadLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_hasFallbackCache && now < _fallbackExpiresAt)
                return _cachedFallback;

            await using var session = store.QuerySession();
            _cachedFallback = await session.Query<EmbeddingConfig>().FirstOrDefaultAsync(ct);
            _fallbackExpiresAt = now + CacheTtl;
            _hasFallbackCache = true;
            return _cachedFallback;
        }
        finally
        {
            _loadLock.Release();
        }
    }
}
