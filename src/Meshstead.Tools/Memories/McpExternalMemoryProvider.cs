using System.Diagnostics;
using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Memories;

/// <summary>
/// <see cref="IExternalMemoryProvider"/> that delegates recall and retain to a configured <see cref="McpServer"/>
/// tool pair under <see cref="ExternalMemoryProviderKind.Mcp"/>.
/// </summary>
public sealed class McpExternalMemoryProvider : IExternalMemoryProvider
{
    public const string DefaultRecallQueryArg = "query";
    public const string DefaultRetainTextArg = "content";
    public const string DefaultForgetIdArg = "id";

    private readonly IDocumentStore _store;
    private readonly IServiceScopeFactory? _scopes;
    private readonly McpServerStore? _directMcpServers;
    private readonly IMcpClient? _directMcpHttp;
    private readonly IMcpStdioClient _mcpStdio;
    private readonly InternalDestinations? _directDestinations;
    private readonly ILogger<McpExternalMemoryProvider> _logger;

    [ActivatorUtilitiesConstructor]
    public McpExternalMemoryProvider(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        IMcpStdioClient mcpStdio,
        ILogger<McpExternalMemoryProvider> logger)
    {
        _store = store;
        _scopes = scopes;
        _mcpStdio = mcpStdio;
        _logger = logger;
    }

    internal McpExternalMemoryProvider(
        IDocumentStore store,
        McpServerStore mcpServers,
        IMcpClient mcpHttp,
        IMcpStdioClient mcpStdio,
        InternalDestinations destinations,
        ILogger<McpExternalMemoryProvider> logger)
    {
        _store = store;
        _directMcpServers = mcpServers;
        _directMcpHttp = mcpHttp;
        _mcpStdio = mcpStdio;
        _directDestinations = destinations;
        _logger = logger;
    }

    public async Task<ExternalMemoryRecallResult> RecallAsync(ExternalMemoryRecallRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || string.IsNullOrWhiteSpace(request.ScopeKey))
            return ExternalMemoryRecallResult.NotConfigured;

        var config = await LoadConfigAsync(request.OrgId, ct);
        if (!IsActive(config))
            return ExternalMemoryRecallResult.NotConfigured;

        await using var scope = _scopes?.CreateAsyncScope();
        var mcpServers = _directMcpServers ?? scope!.Value.ServiceProvider.GetRequiredService<McpServerStore>();
        var server = await mcpServers.FindBySlugAsync(new OrgId(request.OrgId), config!.McpServerSlug!, ct);
        if (server is null || !server.Enabled || !HasTool(server, config.McpRecallTool!))
        {
            _logger.LogWarning("MCP external memory server '{Slug}' or tool '{Tool}' is missing or disabled for org {OrgId}",
                config.McpServerSlug, config.McpRecallTool, request.OrgId);
            return ExternalMemoryRecallResult.Failed(config.Mode);
        }

        var queryArg = string.IsNullOrWhiteSpace(config.McpRecallQueryArg) ? DefaultRecallQueryArg : config.McpRecallQueryArg.Trim();
        var scopeArg = string.IsNullOrWhiteSpace(config.McpScopeArg) ? null : config.McpScopeArg.Trim();

        using var timeoutCts = TimeoutTokenSource(config, ct);

        if (scopeArg is null)
        {
            var argsJson = BuildArgs(queryArg, request.Query, scopeArg: null, bankKey: null);
            var single = await CallToolAsync(server, request.OrgId, request.RoomId, config.McpRecallTool!, argsJson, ct, timeoutCts.Token);
            if (!single.Succeeded)
                return ExternalMemoryRecallResult.Failed(config.Mode);
            var parsed = HttpExternalMemoryProvider.ParseTextOrJson(single.Content, request.Limit);
            return new ExternalMemoryRecallResult(Configured: true, Succeeded: true, config.Mode, parsed);
        }

        var resolved = ExternalMemoryBankResolver.Resolve(
            config,
            new ExternalMemoryBankContext(
                request.OrgId,
                request.ScopeKey,
                request.PersonId,
                request.RoomId,
                request.AgentId,
                request.IsPrivateChat,
                request.SharedAgentMemory,
                request.ExcludePrivateWritesFromShared,
                request.AudienceGroupIds));

        var bankKeys = new List<string>(1 + resolved.AdditionalReadOnlyBankKeys.Count) { resolved.PrimaryBankKey };
        bankKeys.AddRange(resolved.AdditionalReadOnlyBankKeys);

        var results = await Task.WhenAll(bankKeys.Select(async bankKey =>
        {
            var argsJson = BuildArgs(queryArg, request.Query, scopeArg, bankKey);
            return await CallToolAsync(server, request.OrgId, request.RoomId, config.McpRecallTool!, argsJson, ct, timeoutCts.Token);
        }));

        if (!results.Any(r => r.Succeeded))
            return ExternalMemoryRecallResult.Failed(config.Mode);

        var seenTexts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<ExternalMemoryEntry>();
        foreach (var result in results)
        {
            if (!result.Succeeded) continue;
            foreach (var entry in HttpExternalMemoryProvider.ParseTextOrJson(result.Content, request.Limit))
            {
                if (merged.Count >= request.Limit) break;
                if (seenTexts.Add(entry.Text))
                    merged.Add(entry);
            }
            if (merged.Count >= request.Limit) break;
        }

        return new ExternalMemoryRecallResult(Configured: true, Succeeded: true, config.Mode, merged);
    }

    public async Task<bool> RetainAsync(ExternalMemoryRetainRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Text) || string.IsNullOrWhiteSpace(request.ScopeKey))
            return false;

        var config = await LoadConfigAsync(request.OrgId, ct);
        if (!IsActive(config) || string.IsNullOrWhiteSpace(config!.McpRetainTool))
            return false;

        await using var scope = _scopes?.CreateAsyncScope();
        var mcpServers = _directMcpServers ?? scope!.Value.ServiceProvider.GetRequiredService<McpServerStore>();
        var server = await mcpServers.FindBySlugAsync(new OrgId(request.OrgId), config.McpServerSlug!, ct);
        if (server is null || !server.Enabled || !HasTool(server, config.McpRetainTool))
        {
            _logger.LogWarning("MCP external memory retain server '{Slug}' or tool '{Tool}' is missing or disabled for org {OrgId}",
                config.McpServerSlug, config.McpRetainTool, request.OrgId);
            return false;
        }

        var textArg = string.IsNullOrWhiteSpace(config.McpRetainTextArg) ? DefaultRetainTextArg : config.McpRetainTextArg.Trim();
        var scopeArg = string.IsNullOrWhiteSpace(config.McpScopeArg) ? null : config.McpScopeArg.Trim();

        string? bankKey = null;
        if (scopeArg is not null)
        {
            bankKey = ExternalMemoryBankResolver.Resolve(
                config,
                new ExternalMemoryBankContext(
                    request.OrgId,
                    request.ScopeKey,
                    request.PersonId,
                    request.RoomId,
                    request.AgentId,
                    request.IsPrivateChat,
                    request.SharedAgentMemory,
                    request.ExcludePrivateWritesFromShared,
                    request.AudienceGroupIds)).PrimaryBankKey;
        }

        var argsJson = BuildArgs(textArg, request.Text, scopeArg, bankKey);
        using var timeoutCts = TimeoutTokenSource(config, ct);
        var result = await CallToolAsync(server, request.OrgId, request.RoomId, config.McpRetainTool, argsJson, ct, timeoutCts.Token);
        return result.Succeeded;
    }

    public async Task<ExternalMemoryForgetResult> ForgetAsync(ExternalMemoryForgetRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ScopeKey))
            return ExternalMemoryForgetResult.NotConfigured;

        var config = await LoadConfigAsync(request.OrgId, ct);
        if (!IsActive(config))
            return ExternalMemoryForgetResult.NotConfigured;

        if (string.IsNullOrWhiteSpace(config!.McpForgetTool))
            return ExternalMemoryForgetResult.NotSupported("No MCP forget tool is configured.");

        var distinctIds = request.DocumentIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (distinctIds.Count == 0)
            return ExternalMemoryForgetResult.Deleted(0);

        await using var scope = _scopes?.CreateAsyncScope();
        var mcpServers = _directMcpServers ?? scope!.Value.ServiceProvider.GetRequiredService<McpServerStore>();
        var server = await mcpServers.FindBySlugAsync(new OrgId(request.OrgId), config.McpServerSlug!, ct);
        if (server is null || !server.Enabled || !HasTool(server, config.McpForgetTool))
        {
            _logger.LogWarning("MCP external memory forget server '{Slug}' or tool '{Tool}' is missing or disabled for org {OrgId}",
                config.McpServerSlug, config.McpForgetTool, request.OrgId);
            return ExternalMemoryForgetResult.Failed("MCP forget tool unavailable.");
        }

        var idArg = string.IsNullOrWhiteSpace(config.McpForgetIdArg) ? DefaultForgetIdArg : config.McpForgetIdArg.Trim();
        var scopeArg = string.IsNullOrWhiteSpace(config.McpScopeArg) ? null : config.McpScopeArg.Trim();

        string? bankKey = null;
        if (scopeArg is not null)
        {
            bankKey = ExternalMemoryBankResolver.Resolve(
                config,
                new ExternalMemoryBankContext(
                    request.OrgId,
                    request.ScopeKey,
                    request.PersonId,
                    request.RoomId,
                    request.AgentId,
                    request.IsPrivateChat,
                    request.SharedAgentMemory,
                    request.ExcludePrivateWritesFromShared,
                    request.AudienceGroupIds)).PrimaryBankKey;
        }

        using var timeoutCts = TimeoutTokenSource(config, ct);
        var deleted = 0;
        foreach (var docId in distinctIds)
        {
            var argsJson = BuildArgs(idArg, docId, scopeArg, bankKey);
            var result = await CallToolAsync(server, request.OrgId, request.RoomId, config.McpForgetTool, argsJson, ct, timeoutCts.Token);
            if (!result.Succeeded)
                return ExternalMemoryForgetResult.Failed("MCP forget tool call failed.");
            deleted++;
        }

        return ExternalMemoryForgetResult.Deleted(deleted);
    }

    public async Task<ExternalMemoryHealthResult> CheckHealthAsync(ExternalMemoryConfig config, CancellationToken ct)
    {
        if (!IsActive(config))
            return new ExternalMemoryHealthResult(Configured: false, Reachable: false, StatusCode: null, LatencyMs: 0);

        var sw = Stopwatch.StartNew();
        await using var scope = _scopes?.CreateAsyncScope();
        var mcpServers = _directMcpServers ?? scope!.Value.ServiceProvider.GetRequiredService<McpServerStore>();
        var server = await mcpServers.FindBySlugAsync(new OrgId(config.OrgId), config.McpServerSlug!, ct);
        if (server is null || !server.Enabled || !HasTool(server, config.McpRecallTool!))
        {
            sw.Stop();
            return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: 404, LatencyMs: sw.ElapsedMilliseconds);
        }

        if (!string.IsNullOrWhiteSpace(config.McpRetainTool) && !HasTool(server, config.McpRetainTool))
        {
            sw.Stop();
            return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: 404, LatencyMs: sw.ElapsedMilliseconds);
        }

        if (!string.IsNullOrWhiteSpace(config.McpForgetTool) && !HasTool(server, config.McpForgetTool))
        {
            sw.Stop();
            return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: 404, LatencyMs: sw.ElapsedMilliseconds);
        }

        if (server.Transport == McpTransportKind.Stdio)
        {
            sw.Stop();
            return new ExternalMemoryHealthResult(Configured: true, Reachable: true, StatusCode: 200, LatencyMs: sw.ElapsedMilliseconds);
        }

        if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out _))
        {
            sw.Stop();
            return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: null, LatencyMs: sw.ElapsedMilliseconds);
        }

        using var timeoutCts = TimeoutTokenSource(config, ct);
        try
        {
            var secret = await mcpServers.OpenSecretAsync(server, timeoutCts.Token);
            if (server.AuthKind != McpAuthKind.None && secret is null)
            {
                sw.Stop();
                return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: 401, LatencyMs: sw.ElapsedMilliseconds);
            }

            IReadOnlyList<ApprovedDestination> approvedList = [];
            var destinations = _directDestinations ?? scope!.Value.ServiceProvider.GetRequiredService<InternalDestinations>();
            var mcpHttp = _directMcpHttp ?? scope!.Value.ServiceProvider.GetRequiredService<IMcpClient>();
            if (await destinations.FindAsync(new OrgId(config.OrgId), endpoint.Host, endpoint.Port, timeoutCts.Token) is { Addresses.Count: > 0 } approved)
                approvedList = [ApprovedDestination.Of(approved)];

            await mcpHttp.DiscoverToolsAsync(
                server.Slug,
                server.Name,
                endpoint,
                server.AuthKind,
                server.AuthHeaderName,
                secret,
                approvedList,
                timeoutCts.Token);
            sw.Stop();
            return new ExternalMemoryHealthResult(Configured: true, Reachable: true, StatusCode: 200, LatencyMs: sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: null, LatencyMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is McpClientException or HttpRequestException or InvalidOperationException)
        {
            sw.Stop();
            _logger.LogWarning("MCP external memory health check failed ({ErrorType}) for org {OrgId}", ex.GetType().Name, config.OrgId);
            return new ExternalMemoryHealthResult(Configured: true, Reachable: false, StatusCode: null, LatencyMs: sw.ElapsedMilliseconds);
        }
    }

    public Task<bool> ConsolidateAsync(Guid orgId, string bankKey, CancellationToken ct) =>
        Task.FromResult(false);

    private async Task<(bool Succeeded, string Content)> CallToolAsync(
        McpServer server,
        Guid orgId,
        Guid? roomId,
        string remoteToolName,
        string argumentsJson,
        CancellationToken callerCt,
        CancellationToken timeoutCt)
    {
        try
        {
            await using var scope = _scopes?.CreateAsyncScope();
            var mcpServers = _directMcpServers ?? scope!.Value.ServiceProvider.GetRequiredService<McpServerStore>();
            McpCallResult result;
            if (server.Transport == McpTransportKind.Stdio)
            {
                var env = await mcpServers.OpenEnvAsync(server, timeoutCt);
                RoomId? room = roomId is { } rid ? new RoomId(rid) : null;
                result = await _mcpStdio.CallToolAsync(
                    new OrgId(orgId),
                    room,
                    server,
                    env,
                    remoteToolName,
                    argumentsJson,
                    timeoutCt,
                    server.PlainEnv);
            }
            else
            {
                if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out _))
                    return (false, "");

                var secret = await mcpServers.OpenSecretAsync(server, timeoutCt);
                if (server.AuthKind != McpAuthKind.None && secret is null)
                    return (false, "");

                IReadOnlyList<ApprovedDestination> approvedList = [];
                var destinations = _directDestinations ?? scope!.Value.ServiceProvider.GetRequiredService<InternalDestinations>();
                var mcpHttp = _directMcpHttp ?? scope!.Value.ServiceProvider.GetRequiredService<IMcpClient>();
                if (await destinations.FindAsync(new OrgId(orgId), endpoint.Host, endpoint.Port, timeoutCt) is { Addresses.Count: > 0 } approved)
                    approvedList = [ApprovedDestination.Of(approved)];

                result = await mcpHttp.CallToolAsync(server, secret, approvedList, remoteToolName, argumentsJson, timeoutCt);
            }

            if (result.IsError)
            {
                _logger.LogWarning("MCP external memory tool '{Tool}' on '{Slug}' returned an error for org {OrgId}",
                    remoteToolName, server.Slug, orgId);
                return (false, "");
            }

            return (true, result.Content ?? "");
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
        {
            _logger.LogWarning("MCP external memory tool '{Tool}' on '{Slug}' timed out for org {OrgId}",
                remoteToolName, server.Slug, orgId);
            return (false, "");
        }
        catch (Exception ex) when (ex is McpClientException or InvalidOperationException or HttpRequestException)
        {
            _logger.LogWarning("MCP external memory tool '{Tool}' error ({ErrorType}) for org {OrgId}",
                remoteToolName, ex.GetType().Name, orgId);
            return (false, "");
        }
    }

    private async Task<ExternalMemoryConfig?> LoadConfigAsync(Guid orgId, CancellationToken ct)
    {
        await using var session = _store.QuerySession();
        return await session.LoadAsync<ExternalMemoryConfig>(orgId, ct);
    }

    private static bool IsActive(ExternalMemoryConfig? config) =>
        config is not null
        && config.ProviderKind == ExternalMemoryProviderKind.Mcp
        && !string.IsNullOrWhiteSpace(config.McpServerSlug)
        && !string.IsNullOrWhiteSpace(config.McpRecallTool);

    private static bool HasTool(McpServer server, string remoteToolName) =>
        server.Tools?.Any(t => string.Equals(t.RemoteName, remoteToolName, StringComparison.Ordinal)) == true;

    private static string BuildArgs(string primaryKey, string primaryValue, string? scopeArg, string? bankKey)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [primaryKey] = primaryValue,
        };
        if (!string.IsNullOrWhiteSpace(scopeArg) && !string.IsNullOrWhiteSpace(bankKey))
            dict[scopeArg] = bankKey;
        return JsonSerializer.Serialize(dict);
    }

    private static CancellationTokenSource TimeoutTokenSource(ExternalMemoryConfig config, CancellationToken ct)
    {
        var seconds = Math.Clamp(config.TimeoutSeconds, ExternalMemoryConfig.MinTimeoutSeconds, ExternalMemoryConfig.MaxTimeoutSeconds);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }
}
