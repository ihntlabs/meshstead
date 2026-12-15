using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Headless LAN bridge runner for <c>meshstead-node --profile lan-bridge</c>.
/// Serves <c>bridge_ha_*</c> (Home Assistant REST API with Wall-2 domain/read-only guardrails and token custody)
/// and <c>bridge_mcp_*</c> (LAN MCP servers via <see cref="NodeMcpClient"/>), while hard-blocking all <c>device_*</c> tools.
/// </summary>
public sealed partial class NodeLanBridgeRunner : IAsyncDisposable
{
    public const string HaTokenKeychainAccount = "meshstead-bridge:ha_token";
    private const int MaxPayloadBytes = 4096;
    private const int MaxEntitiesOutputChars = 6000;
    private const int MaxStateOutputChars = 4000;

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex SegmentPattern();

    [GeneratedRegex(@"^[a-z0-9_]{1,64}\.[a-z0-9_]{1,128}$")]
    private static partial Regex EntityIdPattern();

    [GeneratedRegex("[^a-zA-Z0-9_]")]
    private static partial Regex NonIdentChar();

    private readonly NodePolicy _policy;
    private readonly NodeStorage? _storage;
    private readonly HttpMessageInvoker _haHttp;
    private readonly bool _ownsHaHttp;
    private readonly Action<string>? _log;
    private readonly Func<LocalMcpServerConfig, NodeMcpClient>? _mcpFactory;
    private readonly string?[] _extraSecrets;

    private readonly Dictionary<string, (NodeMcpClient Client, LocalMcpServerConfig Server, string RemoteTool)> _mcpTools = new(StringComparer.Ordinal);
    private readonly List<NodeMcpClient> _mcpClients = [];
    private IReadOnlyList<NodeBridgeServiceInfo> _services = [];
    private IReadOnlyList<NodeAdvertisedMcpServer> _mcpServers = [];

    private string? _haBaseUrl;
    private string? _haToken;
    private string _haHomeName = "Home Assistant";

    public NodeLanBridgeRunner(
        NodePolicy policy,
        NodeStorage? storage = null,
        HttpMessageInvoker? haHttp = null,
        Action<string>? log = null,
        Func<LocalMcpServerConfig, NodeMcpClient>? mcpClientFactory = null,
        params string?[] extraSecrets)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _storage = storage;
        _ownsHaHttp = haHttp is null;
        _haHttp = haHttp ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _log = log;
        _mcpFactory = mcpClientFactory;
        _extraSecrets = extraSecrets;
    }

    public IReadOnlyList<NodeBridgeServiceInfo> AdvertisedServices => _services;
    public IReadOnlyList<NodeAdvertisedMcpServer> AdvertisedMcpServers => _mcpServers;

    public IReadOnlyList<string> GetCapabilities()
    {
        var caps = new List<string>();
        if (_services.Any(s => s.Type == "home_assistant" && s.Healthy))
        {
            caps.Add("bridge_ha_list_entities");
            caps.Add("bridge_ha_get_state");
            caps.Add("bridge_ha_call_service");
        }
        caps.AddRange(_mcpTools.Keys);
        return caps;
    }

    public static (string? Url, string? Token, string Source) ResolveHaCredentials(
        LanBridgeHomeAssistantConfig? haConfig,
        NodeStorage? storage)
    {
        var supervisorToken = Environment.GetEnvironmentVariable("SUPERVISOR_TOKEN");
        var envUrl = Environment.GetEnvironmentVariable("MESHSTEAD_BRIDGE_HA_URL");
        var envToken = Environment.GetEnvironmentVariable("MESHSTEAD_BRIDGE_HA_TOKEN");

        var url = !string.IsNullOrWhiteSpace(envUrl)
            ? envUrl.Trim()
            : !string.IsNullOrWhiteSpace(haConfig?.Url)
                ? haConfig.Url.Trim()
                : !string.IsNullOrWhiteSpace(supervisorToken)
                    ? "http://supervisor/core"
                    : null;

        if (!string.IsNullOrWhiteSpace(supervisorToken))
            return (url, supervisorToken.Trim(), "SUPERVISOR_TOKEN");

        if (!string.IsNullOrWhiteSpace(envToken))
            return (url, envToken.Trim(), "MESHSTEAD_BRIDGE_HA_TOKEN");

        if (!string.IsNullOrWhiteSpace(haConfig?.TokenEnv)
            && Environment.GetEnvironmentVariable(haConfig.TokenEnv.Trim()) is { Length: > 0 } customEnv)
        {
            return (url, customEnv.Trim(), haConfig.TokenEnv.Trim());
        }

        if (storage is not null
            && storage.Keychain.Kind != NodeKeychainKind.None
            && storage.Keychain.TryLoad(HaTokenKeychainAccount, inlineProtectedBlob: null, out var keychainToken, out _)
            && !string.IsNullOrWhiteSpace(keychainToken))
        {
            return (url, keychainToken.Trim(), storage.Keychain.StorageLabel);
        }

        if (!string.IsNullOrWhiteSpace(haConfig?.Token))
            return (url, haConfig.Token.Trim(), "policy.json");

        return (url, null, "none");
    }

    public static string BuildMcpToolName(string serverSlug, string remoteToolName)
    {
        var s = NonIdentChar().Replace(serverSlug, "_").Trim('_').ToLowerInvariant();
        var t = NonIdentChar().Replace(remoteToolName, "_").Trim('_').ToLowerInvariant();
        var combined = $"bridge_mcp_{s}_{t}";
        return combined.Length <= 64 ? combined : combined[..64];
    }

    /// <summary>Probes configured Home Assistant and LAN MCP servers and refreshes advertised capabilities.</summary>
    public async Task ProbeAsync(CancellationToken ct)
    {
        var services = new List<NodeBridgeServiceInfo>();
        var haCfg = _policy.LanBridge?.HomeAssistant;
        var (haUrl, haToken, _) = ResolveHaCredentials(haCfg, _storage);

        if ((haCfg?.Enabled == true || (!string.IsNullOrWhiteSpace(haUrl) && !string.IsNullOrWhiteSpace(haToken)))
            && !string.IsNullOrWhiteSpace(haUrl))
        {
            if (!NodePolicy.TryValidateLocalMcpHttpUrl(haUrl, allowLan: true, out var validatedUri, out var urlErr) || validatedUri is null)
            {
                services.Add(new NodeBridgeServiceInfo("home_assistant", "home_assistant", "Home Assistant", Healthy: false, ReadOnly: haCfg?.ReadOnly ?? false, Error: urlErr));
            }
            else if (string.IsNullOrWhiteSpace(haToken))
            {
                services.Add(new NodeBridgeServiceInfo("home_assistant", "home_assistant", "Home Assistant", Healthy: false, ReadOnly: haCfg?.ReadOnly ?? false, Error: "Home Assistant token is not configured."));
            }
            else
            {
                _haBaseUrl = validatedUri.ToString().TrimEnd('/');
                _haToken = haToken;
                var probe = await ProbeHomeAssistantAsync(ct).ConfigureAwait(false);
                services.Add(probe);
            }
        }

        _services = services;

        foreach (var old in _mcpClients)
        {
            try { await old.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _mcpClients.Clear();
        _mcpTools.Clear();

        var advertisedMcps = new List<NodeAdvertisedMcpServer>();
        var mcpConfigs = _policy.LanBridge?.McpServers ?? [];
        foreach (var srv in mcpConfigs)
        {
            if (srv.Posture == NodeLocalMcpPosture.Off)
                continue;

            try
            {
                var client = CreateMcpClient(srv);
                _mcpClients.Add(client);
                var discovered = await client.InitializeAndListToolsAsync(ct).ConfigureAwait(false);
                var allowedSet = srv.AllowedTools is { Count: > 0 } ? srv.AllowedTools.ToHashSet(StringComparer.Ordinal) : null;
                var disabledSet = srv.DisabledTools is { Count: > 0 } ? srv.DisabledTools.ToHashSet(StringComparer.Ordinal) : null;

                var filtered = new List<NodeAdvertisedMcpTool>();
                foreach (var tool in discovered)
                {
                    if (disabledSet is not null && disabledSet.Contains(tool.RemoteName)) continue;
                    if (allowedSet is not null && !allowedSet.Contains(tool.RemoteName)) continue;
                    var projectedName = BuildMcpToolName(srv.Slug, tool.RemoteName);
                    _mcpTools[projectedName] = (client, srv, tool.RemoteName);
                    filtered.Add(tool);
                }

                advertisedMcps.Add(new NodeAdvertisedMcpServer(
                    srv.Slug,
                    srv.Name,
                    srv.Posture,
                    srv.VisionOnly,
                    Healthy: true,
                    Error: null,
                    Tools: filtered));
            }
            catch (Exception ex)
            {
                var msg = Scrub(ex.Message);
                _log?.Invoke($"LAN MCP server '{srv.Slug}' probe failed: {msg}");
                advertisedMcps.Add(new NodeAdvertisedMcpServer(
                    srv.Slug,
                    srv.Name,
                    srv.Posture,
                    srv.VisionOnly,
                    Healthy: false,
                    Error: msg));
            }
        }

        _mcpServers = advertisedMcps;
    }

    private NodeMcpClient CreateMcpClient(LocalMcpServerConfig srv)
    {
        if (_mcpFactory is not null)
            return _mcpFactory(srv);

        INodeMcpTransport transport = srv.Transport == NodeLocalMcpTransport.Http
            ? new HttpNodeMcpTransport(srv.Url ?? "", allowLan: true, srv.AuthHeaderName, srv.AuthToken)
            : new ProcessNodeMcpTransport(
                srv.Command ?? "",
                srv.Args,
                srv.Env,
                srv.WorkingDirectory,
                _policy.AllowedEnv,
                _log,
                KnownSecrets());

        return new NodeMcpClient(srv.Slug, transport, knownSecrets: KnownSecrets());
    }

    private async Task<NodeBridgeServiceInfo> ProbeHomeAssistantAsync(CancellationToken ct)
    {
        var readOnly = _policy.LanBridge?.HomeAssistant?.ReadOnly ?? false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{_haBaseUrl}/api/config");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _haToken);
            using var resp = await _haHttp.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new NodeBridgeServiceInfo(
                    "home_assistant",
                    "home_assistant",
                    "Home Assistant",
                    Healthy: false,
                    ReadOnly: readOnly,
                    Error: $"Home Assistant returned HTTP {(int)resp.StatusCode}.");
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("location_name", out var loc)
                && loc.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(loc.GetString()))
            {
                _haHomeName = loc.GetString()!.Trim();
            }

            return new NodeBridgeServiceInfo("home_assistant", "home_assistant", _haHomeName, Healthy: true, ReadOnly: readOnly);
        }
        catch (Exception ex)
        {
            return new NodeBridgeServiceInfo(
                "home_assistant",
                "home_assistant",
                "Home Assistant",
                Healthy: false,
                ReadOnly: readOnly,
                Error: Scrub(ex.Message));
        }
    }

    public async Task<NodeToolResponse> ExecuteAsync(NodeToolRequest req, CancellationToken ct)
    {
        if (req.Tool.StartsWith("device_", StringComparison.Ordinal))
        {
            return Fail(req.CallKey, NodeToolErrorCode.PolicyOff,
                "Personal desktop tools (device_*) are permanently disabled on a LAN bridge.");
        }

        return req.Tool switch
        {
            "bridge_ha_list_entities" => await HaListEntitiesAsync(req, ct).ConfigureAwait(false),
            "bridge_ha_get_state" => await HaGetStateAsync(req, ct).ConfigureAwait(false),
            "bridge_ha_call_service" => await HaCallServiceAsync(req, ct).ConfigureAwait(false),
            _ when req.Tool.StartsWith("bridge_mcp_", StringComparison.Ordinal) =>
                await ExecuteBridgeMcpAsync(req, ct).ConfigureAwait(false),
            _ => Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, $"Unknown LAN bridge tool '{req.Tool}'."),
        };
    }

    private async Task<NodeToolResponse> HaListEntitiesAsync(NodeToolRequest req, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_haBaseUrl) || string.IsNullOrEmpty(_haToken))
            return Fail(req.CallKey, NodeToolErrorCode.DriverUnavailable, "Home Assistant is not configured on this LAN bridge.");

        if (!TryParseObject(req.ArgumentsJson, out var root))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "The arguments must be a JSON object.");

        var domain = OptionalString(root, "domain", out var badDomain);
        if (badDomain || (domain is not null && domain.Length > 0 && !SegmentPattern().IsMatch(domain)))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "\"domain\" must be a lowercase Home Assistant domain.");
        domain = string.IsNullOrEmpty(domain) ? null : domain;

        var query = OptionalString(root, "query", out var badQuery);
        if (badQuery || (query is not null && query.Length > 100))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "\"query\" must be a string up to 100 characters.");
        query = string.IsNullOrEmpty(query) ? null : query;

        var limit = 40;
        if (root.TryGetProperty("limit", out var limEl) && limEl.ValueKind != JsonValueKind.Null)
        {
            if (limEl.ValueKind != JsonValueKind.Number || !limEl.TryGetInt32(out limit) || limit is < 1 or > 100)
                return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "\"limit\" must be an integer between 1 and 100.");
        }

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Get, $"{_haBaseUrl}/api/states");
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _haToken);
            using var resp = await _haHttp.SendAsync(httpReq, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return Fail(req.CallKey, NodeToolErrorCode.ProcessFailed, $"Home Assistant returned HTTP {(int)resp.StatusCode}.");

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return Fail(req.CallKey, NodeToolErrorCode.ProcessFailed, "Home Assistant returned unexpected state payload.");

            var rows = new List<(string EntityId, string Line)>();
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var entityId = GetString(entry, "entity_id");
                if (string.IsNullOrWhiteSpace(entityId)) continue;

                var dot = entityId.IndexOf('.', StringComparison.Ordinal);
                var entityDomain = dot > 0 ? entityId[..dot] : "";
                if (!IsDomainAllowed(entityDomain)) continue;
                if (domain is not null && !entityId.StartsWith(domain + ".", StringComparison.OrdinalIgnoreCase)) continue;

                var friendly = entry.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object
                    ? Flatten(GetString(attrs, "friendly_name"), 80)
                    : "";
                if (query is not null
                    && !entityId.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !friendly.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var state = Flatten(GetString(entry, "state"), 80);
                var unit = attrs.ValueKind == JsonValueKind.Object ? Flatten(GetString(attrs, "unit_of_measurement"), 16) : "";
                var stateWithUnit = string.IsNullOrEmpty(unit) ? state : $"{state} {unit}";
                var label = string.IsNullOrEmpty(friendly) ? "" : $" ({friendly})";
                rows.Add((entityId, $"- {Flatten(entityId, 160)}: {stateWithUnit}{label}"));
            }

            if (rows.Count == 0)
                return new NodeToolResponse(req.CallKey, true, "No matching Home Assistant entities found.");

            rows.Sort((a, b) => string.CompareOrdinal(a.EntityId, b.EntityId));
            var sb = new StringBuilder();
            var shown = 0;
            foreach (var row in rows)
            {
                if (shown >= limit) break;
                if (shown > 0 && sb.Length + row.Line.Length + 80 > MaxEntitiesOutputChars) break;
                sb.AppendLine(row.Line);
                shown++;
            }
            if (rows.Count > shown)
                sb.AppendLine($"Showing {shown} of {rows.Count} matching entities; narrow domain or query for more.");

            return new NodeToolResponse(req.CallKey, true, Scrub(sb.ToString().TrimEnd()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(req.CallKey, NodeToolErrorCode.ProcessFailed, Scrub($"Home Assistant request failed: {ex.Message}"));
        }
    }

    private async Task<NodeToolResponse> HaGetStateAsync(NodeToolRequest req, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_haBaseUrl) || string.IsNullOrEmpty(_haToken))
            return Fail(req.CallKey, NodeToolErrorCode.DriverUnavailable, "Home Assistant is not configured on this LAN bridge.");

        if (!TryParseObject(req.ArgumentsJson, out var root))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "The arguments must be a JSON object.");

        var entityId = OptionalString(root, "entity_id", out var badId)?.ToLowerInvariant();
        if (badId || string.IsNullOrEmpty(entityId) || !EntityIdPattern().IsMatch(entityId))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "\"entity_id\" must look like \"domain.entity_name\".");

        var entityDomain = entityId[..entityId.IndexOf('.', StringComparison.Ordinal)];
        if (!IsDomainAllowed(entityDomain))
            return Fail(req.CallKey, NodeToolErrorCode.PolicyOff, $"Domain '{entityDomain}' is blocked by local bridge policy.");

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Get, $"{_haBaseUrl}/api/states/{entityId}");
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _haToken);
            using var resp = await _haHttp.SendAsync(httpReq, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var msg = (int)resp.StatusCode == 404
                    ? $"Entity '{entityId}' was not found in Home Assistant."
                    : $"Home Assistant returned HTTP {(int)resp.StatusCode}.";
                return Fail(req.CallKey, NodeToolErrorCode.NotFound, msg);
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object)
                return Fail(req.CallKey, NodeToolErrorCode.ProcessFailed, "Home Assistant returned unexpected state payload.");

            var sb = new StringBuilder();
            sb.AppendLine($"Entity: {Flatten(GetString(obj, "entity_id") ?? entityId, 160)}");
            sb.AppendLine($"State: {Flatten(GetString(obj, "state"), 120)}");
            if (GetString(obj, "last_changed") is { } changed) sb.AppendLine($"Last changed: {Flatten(changed, 64)}");
            if (GetString(obj, "last_updated") is { } updated) sb.AppendLine($"Last updated: {Flatten(updated, 64)}");

            if (obj.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
            {
                var count = 0;
                foreach (var prop in attrs.EnumerateObject())
                {
                    if (count >= 25 || sb.Length > MaxStateOutputChars - 120) break;
                    var formatted = prop.Value.ValueKind switch
                    {
                        JsonValueKind.Array or JsonValueKind.Object => Flatten(prop.Value.GetRawText(), 200),
                        JsonValueKind.String => Flatten(prop.Value.GetString(), 200),
                        JsonValueKind.Number => prop.Value.GetRawText(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Null => "null",
                        _ => "",
                    };
                    if (string.IsNullOrEmpty(formatted)) continue;
                    sb.AppendLine($"  {Flatten(prop.Name, 64)}: {formatted}");
                    count++;
                }
            }

            return new NodeToolResponse(req.CallKey, true, Scrub(sb.ToString().TrimEnd()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(req.CallKey, NodeToolErrorCode.ProcessFailed, Scrub($"Home Assistant request failed: {ex.Message}"));
        }
    }

    private async Task<NodeToolResponse> HaCallServiceAsync(NodeToolRequest req, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_haBaseUrl) || string.IsNullOrEmpty(_haToken))
            return Fail(req.CallKey, NodeToolErrorCode.DriverUnavailable, "Home Assistant is not configured on this LAN bridge.");

        var haCfg = _policy.LanBridge?.HomeAssistant;
        if (haCfg?.ReadOnly == true)
            return Fail(req.CallKey, NodeToolErrorCode.PolicyOff, "Home Assistant bridge is configured as read-only.");

        if (!TryParseObject(req.ArgumentsJson, out var root))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "The arguments must be a JSON object.");

        var domain = OptionalString(root, "domain", out var badDomain)?.ToLowerInvariant();
        if (badDomain || string.IsNullOrEmpty(domain) || !SegmentPattern().IsMatch(domain))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "\"domain\" must be a lowercase Home Assistant domain.");

        var service = OptionalString(root, "service", out var badService)?.ToLowerInvariant();
        if (badService || string.IsNullOrEmpty(service) || !SegmentPattern().IsMatch(service))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "\"service\" must be a lowercase Home Assistant service.");

        if (!IsDomainAllowed(domain))
            return Fail(req.CallKey, NodeToolErrorCode.PolicyOff, $"Domain '{domain}' is blocked by local bridge policy.");

        var entityId = OptionalString(root, "entity_id", out var badEntity)?.ToLowerInvariant();
        entityId = string.IsNullOrEmpty(entityId) ? null : entityId;
        if (badEntity || (entityId is not null && !EntityIdPattern().IsMatch(entityId)))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "\"entity_id\" must look like \"domain.entity_name\".");

        using var ms = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind != JsonValueKind.Null)
            {
                if (dataEl.ValueKind != JsonValueKind.Object)
                    return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "\"data\" must be a JSON object.");
                foreach (var prop in dataEl.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "entity_id", StringComparison.Ordinal)) continue;
                    prop.WriteTo(writer);
                }
            }
            if (entityId is not null)
                writer.WriteString("entity_id", entityId);
            writer.WriteEndObject();
        }

        if (ms.Length > MaxPayloadBytes)
            return Fail(req.CallKey, NodeToolErrorCode.TooLarge, $"The service payload cannot exceed {MaxPayloadBytes} bytes.");

        var payloadJson = Encoding.UTF8.GetString(ms.ToArray());

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_haBaseUrl}/api/services/{domain}/{service}")
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
            };
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _haToken);

            using var resp = await _haHttp.SendAsync(httpReq, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return Fail(req.CallKey, NodeToolErrorCode.ProcessFailed,
                    $"Home Assistant returned HTTP {(int)resp.StatusCode} for {domain}.{service}.");
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"Called {domain}.{service}:");
                    var count = 0;
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        if (count >= 20) break;
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var id = Flatten(GetString(item, "entity_id"), 160);
                        var st = Flatten(GetString(item, "state"), 80);
                        if (!string.IsNullOrEmpty(id))
                        {
                            sb.AppendLine($"- {id}: {st}");
                            count++;
                        }
                    }
                    if (count > 0)
                        return new NodeToolResponse(req.CallKey, true, Scrub(sb.ToString().TrimEnd()));
                }
            }

            return new NodeToolResponse(req.CallKey, true, $"Called {domain}.{service} on {entityId ?? _haHomeName}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(req.CallKey, NodeToolErrorCode.ProcessFailed, Scrub($"Home Assistant request failed: {ex.Message}"));
        }
    }

    private async Task<NodeToolResponse> ExecuteBridgeMcpAsync(NodeToolRequest req, CancellationToken ct)
    {
        if (!_mcpTools.TryGetValue(req.Tool, out var entry))
            return Fail(req.CallKey, NodeToolErrorCode.NotFound, $"LAN MCP tool '{req.Tool}' is not available on this bridge.");

        if (!TryParseObject(req.ArgumentsJson, out var args))
            return Fail(req.CallKey, NodeToolErrorCode.InvalidArgs, "The arguments must be a JSON object.");

        var res = await entry.Client.CallToolAsync(entry.RemoteTool, args, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            return Fail(
                req.CallKey,
                res.ErrorCode == NodeToolErrorCode.None ? NodeToolErrorCode.ProcessFailed : res.ErrorCode,
                Scrub(res.ErrorMessage ?? "MCP tool execution failed."));
        }

        var hasBinary = res.ImageBytes is { Length: > 0 };
        return new NodeToolResponse(
            req.CallKey,
            Ok: true,
            Content: Scrub(res.Text),
            HasBinary: hasBinary,
            BinaryMediaType: hasBinary ? (res.ImageMediaType ?? "image/png") : null,
            BinaryLength: hasBinary ? res.ImageBytes!.Length : 0)
        {
            BinaryData = res.ImageBytes,
        };
    }

    private bool IsDomainAllowed(string domain)
    {
        var haCfg = _policy.LanBridge?.HomeAssistant;
        if (haCfg is null) return true;
        if (haCfg.DeniedDomains.Any(d => string.Equals(d, domain, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (haCfg.AllowedDomains.Count > 0
            && !haCfg.AllowedDomains.Any(d => string.Equals(d, domain, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        return true;
    }

    private string?[] KnownSecrets()
    {
        var list = new List<string?>(_extraSecrets.Length + 2) { _haToken };
        list.AddRange(_extraSecrets);
        return [.. list];
    }

    private string Scrub(string text) => NodeSecretScrubber.Scrub(text, KnownSecrets());

    private static NodeToolResponse Fail(string callKey, NodeToolErrorCode code, string message) =>
        new(callKey, Ok: false, Content: "", ErrorCode: code, ErrorMessage: message);

    private static bool TryParseObject(string json, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? OptionalString(JsonElement root, string name, out bool invalid)
    {
        invalid = false;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String)
        {
            invalid = true;
            return null;
        }
        return el.GetString()?.Trim();
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string Flatten(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var flat = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= maxLen ? flat : flat[..maxLen] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _mcpClients)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _mcpClients.Clear();
        if (_ownsHaHttp)
            _haHttp.Dispose();
    }
}
