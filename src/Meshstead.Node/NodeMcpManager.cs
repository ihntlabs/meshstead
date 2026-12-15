using System.Collections.Concurrent;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Manages live <see cref="NodeMcpClient"/> instances for configured personal local app MCP servers,
/// handles tool discovery on startup/policy hot-reload/refresh, and projects capped
/// <see cref="NodeAdvertisedMcpServer"/> summaries for <see cref="NodeHello"/> and <c>device_status</c>.
/// </summary>
public sealed class NodeMcpManager : IAsyncDisposable
{
    private sealed class ManagedServer
    {
        public required LocalMcpServerConfig Config { get; init; }
        public required string Fingerprint { get; init; }
        public NodeMcpClient? Client { get; set; }
        public IReadOnlyList<NodeAdvertisedMcpTool> DiscoveredTools { get; set; } = [];
        public bool Healthy { get; set; } = true;
        public string? Error { get; set; }
        public DateTimeOffset? LastRefreshedAt { get; set; }
    }

    private readonly NodePolicyHolder _policyHolder;
    private readonly Func<LocalMcpServerConfig, NodeMcpClient> _clientFactory;
    private readonly TimeProvider _clock;
    private readonly string? _ownToken;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly ConcurrentDictionary<string, ManagedServer> _servers = new(StringComparer.OrdinalIgnoreCase);

    public NodeMcpManager(
        NodePolicyHolder policyHolder,
        Func<LocalMcpServerConfig, NodeMcpClient>? clientFactory = null,
        TimeProvider? clock = null,
        string? ownToken = null,
        Action<string>? log = null)
    {
        _policyHolder = policyHolder ?? throw new ArgumentNullException(nameof(policyHolder));
        _clock = clock ?? TimeProvider.System;
        _ownToken = ownToken;
        _log = log;
        _clientFactory = clientFactory ?? CreateDefaultClient;
    }

    private NodeMcpClient CreateDefaultClient(LocalMcpServerConfig config)
    {
        INodeMcpTransport transport;
        if (config.Transport == NodeLocalMcpTransport.Http)
        {
            if (string.IsNullOrWhiteSpace(config.Url))
                throw new InvalidOperationException($"MCP server '{config.Slug}' is missing a URL.");

            transport = new HttpNodeMcpTransport(
                config.Url,
                allowLan: false,
                authHeaderName: config.AuthHeaderName,
                authToken: config.AuthToken);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(config.Command))
                throw new InvalidOperationException($"MCP server '{config.Slug}' is missing a command.");

            var extraEnv = config.Env.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            transport = new ProcessNodeMcpTransport(
                config.Command,
                config.Args,
                config.Env,
                config.WorkingDirectory,
                extraEnv,
                _log,
                _ownToken,
                config.AuthToken);
        }

        return new NodeMcpClient(
            config.Slug,
            transport,
            TimeSpan.FromSeconds(NodeLimits.McpCallTimeoutSeconds),
            _clock,
            _ownToken,
            config.AuthToken);
    }

    /// <summary>
    /// Synchronizes managed clients with the current <see cref="NodePolicy.LocalMcpServers"/>
    /// and discovers tools for all non-<see cref="NodeLocalMcpPosture.Off"/> servers.
    /// </summary>
    public async Task DiscoverAllAsync(CancellationToken ct = default)
    {
        await RefreshAsync(slug: null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronizes with policy and refreshes tool discovery for either a single <paramref name="slug"/>
    /// or all configured local MCP servers when <paramref name="slug"/> is null.
    /// </summary>
    public async Task RefreshAsync(string? slug = null, CancellationToken ct = default)
    {
        var configured = _policyHolder.Current.LocalMcpServers;
        var toDispose = new List<NodeMcpClient>();
        var toDiscover = new List<ManagedServer>();

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wantedSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cfg in configured)
            {
                if (string.IsNullOrWhiteSpace(cfg.Slug)) continue;
                wantedSlugs.Add(cfg.Slug);
                var fp = ComputeFingerprint(cfg);

                if (_servers.TryGetValue(cfg.Slug, out var existing))
                {
                    if (!string.Equals(existing.Fingerprint, fp, StringComparison.Ordinal))
                    {
                        if (existing.Client is not null)
                            toDispose.Add(existing.Client);

                        var replacement = new ManagedServer
                        {
                            Config = cfg,
                            Fingerprint = fp,
                        };
                        _servers[cfg.Slug] = replacement;
                        if (cfg.Posture != NodeLocalMcpPosture.Off
                            && (slug is null || string.Equals(cfg.Slug, slug, StringComparison.OrdinalIgnoreCase)))
                        {
                            toDiscover.Add(replacement);
                        }
                    }
                    else
                    {
                        // Update mutable posture/filter settings without restarting process if transport didn't change.
                        var updated = new ManagedServer
                        {
                            Config = cfg,
                            Fingerprint = fp,
                            Client = existing.Client,
                            DiscoveredTools = existing.DiscoveredTools,
                            Healthy = existing.Healthy,
                            Error = existing.Error,
                            LastRefreshedAt = existing.LastRefreshedAt,
                        };
                        _servers[cfg.Slug] = updated;

                        if (cfg.Posture == NodeLocalMcpPosture.Off)
                        {
                            if (existing.Client is not null)
                            {
                                toDispose.Add(existing.Client);
                                updated.Client = null;
                            }
                            updated.DiscoveredTools = [];
                            updated.Healthy = true;
                            updated.Error = null;
                        }
                        else if (slug is null || string.Equals(cfg.Slug, slug, StringComparison.OrdinalIgnoreCase))
                        {
                            if (slug is not null || updated.LastRefreshedAt is null)
                                toDiscover.Add(updated);
                        }
                    }
                }
                else
                {
                    var created = new ManagedServer
                    {
                        Config = cfg,
                        Fingerprint = fp,
                    };
                    _servers[cfg.Slug] = created;
                    if (cfg.Posture != NodeLocalMcpPosture.Off
                        && (slug is null || string.Equals(cfg.Slug, slug, StringComparison.OrdinalIgnoreCase)))
                    {
                        toDiscover.Add(created);
                    }
                }
            }

            foreach (var existingSlug in _servers.Keys.ToList())
            {
                if (!wantedSlugs.Contains(existingSlug) && _servers.TryRemove(existingSlug, out var removed) && removed.Client is not null)
                    toDispose.Add(removed.Client);
            }
        }
        finally
        {
            _syncLock.Release();
        }

        foreach (var client in toDispose)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        foreach (var entry in toDiscover)
        {
            await DiscoverEntryAsync(entry, ct).ConfigureAwait(false);
        }
    }

    private async Task DiscoverEntryAsync(ManagedServer entry, CancellationToken ct)
    {
        try
        {
            entry.Client ??= _clientFactory(entry.Config);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20), _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var tools = await entry.Client.InitializeAndListToolsAsync(linked.Token).ConfigureAwait(false);
            entry.DiscoveredTools = tools;
            entry.Healthy = true;
            entry.Error = null;
            entry.LastRefreshedAt = _clock.GetUtcNow();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            entry.Healthy = false;
            entry.Error = NodeSecretScrubber.Scrub(ex.Message, _ownToken, entry.Config.AuthToken);
            entry.LastRefreshedAt = _clock.GetUtcNow();
            _log?.Invoke($"Local MCP '{entry.Config.Slug}' discovery failed: {entry.Error}");
        }
    }

    /// <summary>
    /// Returns capped <see cref="NodeAdvertisedMcpServer"/> summaries for <see cref="NodeHello"/>
    /// and <c>UiBridgeEvent</c> status updates.
    /// </summary>
    public IReadOnlyList<NodeAdvertisedMcpServer> GetAdvertisedServers()
    {
        var configured = _policyHolder.Current.LocalMcpServers;
        if (configured.Count == 0)
            return [];

        var list = new List<NodeAdvertisedMcpServer>(configured.Count);
        foreach (var cfg in configured)
        {
            if (string.IsNullOrWhiteSpace(cfg.Slug)) continue;
            _servers.TryGetValue(cfg.Slug, out var state);

            var filteredTools = FilterTools(cfg, state?.DiscoveredTools ?? []);
            list.Add(new NodeAdvertisedMcpServer(
                cfg.Slug,
                string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Slug : cfg.Name,
                cfg.Posture,
                cfg.VisionOnly,
                state?.Healthy ?? true,
                state?.Error,
                cfg.Posture == NodeLocalMcpPosture.Off ? [] : filteredTools));
        }

        return NodeMcpPayloadCapper.CapServers(list) ?? [];
    }

    /// <summary>Resolves a <c>device_mcp_*</c> tool name to its server config, client, and remote tool descriptor.</summary>
    public bool TryResolveTool(
        string toolName,
        out LocalMcpServerConfig? config,
        out NodeMcpClient? client,
        out NodeAdvertisedMcpTool? tool)
    {
        config = null;
        client = null;
        tool = null;

        if (!NodeToolNames.IsLocalMcpTool(toolName))
            return false;

        foreach (var cfg in _policyHolder.Current.LocalMcpServers)
        {
            if (string.IsNullOrWhiteSpace(cfg.Slug)) continue;
            if (!_servers.TryGetValue(cfg.Slug, out var state)) continue;

            var filtered = FilterTools(cfg, state.DiscoveredTools);
            foreach (var t in filtered)
            {
                if (string.Equals(NodeToolNames.FormatLocalMcpToolName(cfg.Slug, t.RemoteName), toolName, StringComparison.Ordinal))
                {
                    config = cfg;
                    client = state.Client ??= _clientFactory(cfg);
                    tool = t;
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryGetConfiguredServerForTool(string toolName, out LocalMcpServerConfig? config)
    {
        config = null;
        if (!NodeToolNames.IsLocalMcpTool(toolName))
            return false;

        foreach (var cfg in _policyHolder.Current.LocalMcpServers)
        {
            if (string.IsNullOrWhiteSpace(cfg.Slug)) continue;
            var prefix = NodeToolNames.FormatLocalMcpToolName(cfg.Slug, "");
            // FormatLocalMcpToolName(slug, "") ends with "_tool"; trim "tool" to get "device_mcp_<slug>_".
            var slugPrefix = prefix[..^4];
            if (toolName.StartsWith(slugPrefix, StringComparison.Ordinal))
            {
                config = cfg;
                return true;
            }
        }
        return false;
    }

    public bool TryGetServer(string slug, out LocalMcpServerConfig? config, out bool healthy, out string? error, out int toolCount)
    {
        config = null;
        healthy = true;
        error = null;
        toolCount = 0;
        if (string.IsNullOrWhiteSpace(slug)) return false;
        if (!_servers.TryGetValue(slug.Trim(), out var state)) return false;

        config = state.Config;
        healthy = state.Healthy;
        error = state.Error;
        toolCount = FilterTools(state.Config, state.DiscoveredTools).Count;
        return true;
    }

    private static IReadOnlyList<NodeAdvertisedMcpTool> FilterTools(
        LocalMcpServerConfig cfg,
        IReadOnlyList<NodeAdvertisedMcpTool> discovered)
    {
        if (discovered.Count == 0)
            return [];

        var hasAllow = cfg.AllowedTools is { Count: > 0 };
        var allowSet = hasAllow ? cfg.AllowedTools.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var denySet = cfg.DisabledTools is { Count: > 0 }
            ? cfg.DisabledTools.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var result = new List<NodeAdvertisedMcpTool>(discovered.Count);
        foreach (var t in discovered)
        {
            if (allowSet is not null && !allowSet.Contains(t.RemoteName))
                continue;
            if (denySet is not null && denySet.Contains(t.RemoteName))
                continue;
            result.Add(t);
        }
        return result;
    }

    private static string ComputeFingerprint(LocalMcpServerConfig cfg)
    {
        var envSummary = string.Join(";", cfg.Env.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
        var argsSummary = string.Join("\0", cfg.Args);
        return $"{cfg.Transport}|{cfg.Command}|{argsSummary}|{cfg.Url}|{cfg.AuthHeaderName}|{cfg.AuthToken}|{cfg.WorkingDirectory}|{envSummary}";
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var entry in _servers.Values)
        {
            if (entry.Client is not null)
            {
                try { await entry.Client.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
        _servers.Clear();
        _syncLock.Dispose();
    }
}
