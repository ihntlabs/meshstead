using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.Tools;

namespace Meshstead.Plugins.HomeAssistant;

/// <summary>Shared validation, connection opening, and sensitive-domain approval rules for Home Assistant tools.</summary>
internal static partial class HaTools
{
    public const string ToolGroup = "Home Assistant";
    public const string KindId = "home_assistant";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(35);

    private static readonly HashSet<string> SensitiveDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "lock",
        "alarm_control_panel",
        "cover",
        "valve",
        "siren",
        "homeassistant",
        "hassio",
        "update",
        "script",
        "automation",
        "shell_command",
        "rest_command",
        "notify",
        "camera",
    };

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex SegmentPattern();

    [GeneratedRegex(@"^[a-z0-9_]{1,64}\.[a-z0-9_]{1,128}$")]
    private static partial Regex EntityIdPattern();

    public static bool IsValidSegment(string? value) =>
        !string.IsNullOrEmpty(value) && SegmentPattern().IsMatch(value);

    public static bool IsValidEntityId(string? value) =>
        !string.IsNullOrEmpty(value) && EntityIdPattern().IsMatch(value);

    public static bool IsSensitive(string domain) => SensitiveDomains.Contains(domain);

    public static bool IsPrivateSinglePersonTurn(TurnContext ctx) =>
        ctx.Audience.Count == 1
        && ctx.Audience.Contains(ctx.Speaker)
        && Initiators.BySpeaker(ctx.InitiatedBy, ctx.Speaker);

    public static Visibility TurnVisibility(TurnContext ctx) =>
        ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker)
            ? Visibility.Of(Scope.Person(ctx.Speaker))
            : Visibility.Of(Scope.Room(ctx.Room));

    public static Scope ApprovalScope(TurnContext ctx) =>
        ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker)
            ? Scope.Person(ctx.Speaker)
            : Scope.Room(ctx.Room);

    public static IReadOnlyList<(LanBridgeDevice Bridge, NodeBridgeServiceInfo Service)> FindHaBridges(
        TurnContext ctx,
        IServiceProvider services)
    {
        if (services.GetService(typeof(INodeBridge)) is not INodeBridge nodeBridge)
            return [];

        var bridges = nodeBridge.GetAvailableLanBridges(ctx.Org.Value);
        var matches = new List<(LanBridgeDevice, NodeBridgeServiceInfo)>();
        foreach (var b in bridges)
        {
            if (b.Paused || (!b.Online && !b.InGraceWindow)) continue;
            var ha = b.Services?.FirstOrDefault(s =>
                string.Equals(s.Type, KindId, StringComparison.OrdinalIgnoreCase) && s.Healthy);
            if (ha is not null)
                matches.Add((b, ha));
        }
        return matches;
    }

    public static async Task<ToolResult> InvokeBridgeAsync(
        INodeBridge nodeBridge,
        IReadOnlyList<(LanBridgeDevice Bridge, NodeBridgeServiceInfo Service)> candidates,
        TurnContext ctx,
        string bridgeTool,
        string argumentsJson,
        Visibility vis,
        CancellationToken ct)
    {
        NodeBridgeCallResult? lastResult = null;
        foreach (var (bridge, _) in candidates)
        {
            var req = new LanBridgeCallRequest(
                bridge.DeviceId,
                ctx,
                Guid.NewGuid().ToString("N"),
                bridgeTool,
                argumentsJson,
                ctx.ActingAgent?.Value ?? ctx.Agent.Value,
                (int)Timeout.TotalSeconds);

            var result = await nodeBridge.InvokeLanBridgeAsync(req, onStatus: null, ct);
            if (result.Ok)
                return ToolResult.Ok(result.Content, vis);

            lastResult = result;
            if (!string.Equals(result.ErrorCode, "NotEligibleTurn", StringComparison.Ordinal))
                break;
        }

        return ToolResult.Fail(
            lastResult?.ErrorMessage ?? "Home Assistant LAN bridge call failed.",
            vis);
    }

    public static bool TryParseJsonObject(string json, out JsonElement root)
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

    public static string? OptionalString(JsonElement root, string name, out bool invalid)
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

    public static async Task<(ConnectionUse? Use, string? Refusal)> OpenAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService(typeof(IConnectionAccess)) is not IConnectionAccess access)
            return (null, $"You haven't connected {ToolGroup}. Connect it in Settings > Connections.");

        var use = await access.ForSpeakerAsync(KindId, ct);
        if (use.Http is null)
        {
            var refusal = use.Refusal ?? $"Your {ToolGroup} connection cannot be used right now.";
            use.Dispose();
            return (null, refusal);
        }
        return (use, null);
    }

    public static async Task<ToolResult> RunRequestAsync(Func<Task<ToolResult>> action, Visibility visibility, CancellationToken ct)
    {
        try
        {
            return await action();
        }
        catch (ConnectionNotAllowedException ex)
        {
            return ToolResult.Fail(ex.Message, visibility);
        }
        catch (ConnectionFailedException ex)
        {
            return ToolResult.Fail(ex.Message, visibility);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return ToolResult.Fail(HomeAssistantKind.Unreachable, visibility);
        }
    }

    public static string FormatValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => HaText.Flat(value.GetString(), 200),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        _ => "",
    };
}

/// <summary>Lists entities and current states from the caller's connected Home Assistant.</summary>
public sealed class HaListEntitiesTool : ITool
{
    public const string Name = "ha_list_entities";
    private const int MaxOutputChars = 6000;

    public ToolDefinition Definition { get; } = new(
        Name,
        "List entities and current states from your connected Home Assistant, optionally filtered by domain and search text.",
        """{"type":"object","properties":{"domain":{"type":"string","maxLength":64,"description":"Optional entity domain such as light, switch, sensor, climate, or lock."},"query":{"type":"string","maxLength":100,"description":"Optional substring filter matched against entity_id and friendly_name."},"limit":{"type":"integer","minimum":1,"maximum":100,"description":"Maximum entities to return (1-100, default 40)."}},"additionalProperties":false}""",
        ToolEffect.Read,
        HaTools.Timeout,
        Group: HaTools.ToolGroup);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = HaTools.TurnVisibility(ctx);
        if (!HaTools.TryParseJsonObject(call.ArgumentsJson, out var root))
            return ToolResult.Fail("The arguments must be a JSON object.", vis);

        var domain = HaTools.OptionalString(root, "domain", out var badDomain);
        if (badDomain || (domain is not null && domain.Length > 0 && !HaTools.IsValidSegment(domain)))
            return ToolResult.Fail("\"domain\" must be a lowercase Home Assistant domain like \"light\" or \"sensor\".", vis);
        domain = string.IsNullOrEmpty(domain) ? null : domain;

        var query = HaTools.OptionalString(root, "query", out var badQuery);
        if (badQuery || (query is not null && query.Length > 100))
            return ToolResult.Fail("\"query\" must be a string up to 100 characters.", vis);
        query = string.IsNullOrEmpty(query) ? null : query;

        var limit = 40;
        if (root.TryGetProperty("limit", out var limEl) && limEl.ValueKind != JsonValueKind.Null)
        {
            if (limEl.ValueKind != JsonValueKind.Number || !limEl.TryGetInt32(out limit) || limit is < 1 or > 100)
                return ToolResult.Fail("\"limit\" must be an integer between 1 and 100.", vis);
        }

        ConnectionUse? use = null;
        string? directRefusal = null;
        if (HaTools.IsPrivateSinglePersonTurn(ctx))
            (use, directRefusal) = await HaTools.OpenAsync(services, ct);

        if (use is null)
        {
            var bridgeCandidates = HaTools.FindHaBridges(ctx, services);
            if (bridgeCandidates.Count > 0 && services.GetService(typeof(INodeBridge)) is INodeBridge nodeBridge)
                return await HaTools.InvokeBridgeAsync(nodeBridge, bridgeCandidates, ctx, "bridge_ha_list_entities", call.ArgumentsJson, vis, ct);

            if (directRefusal is not null)
                return ToolResult.Fail(directRefusal, vis);

            (use, directRefusal) = await HaTools.OpenAsync(services, ct);
            if (use is null) return ToolResult.Fail(directRefusal!, vis);
        }

        using (use)
        {
            return await HaTools.RunRequestAsync(async () =>
            {
                var answer = await HaApi.GetAsync(use.Http!, HaApi.States, ct);
                if (answer.Json is not { ValueKind: JsonValueKind.Array } states)
                    return ToolResult.Fail(HaApi.DescribeHttpError(answer.Status), vis);

                var rows = new List<(string EntityId, string Line)>();
                foreach (var entry in states.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var entityId = HaApi.Text(entry, "entity_id");
                    if (string.IsNullOrWhiteSpace(entityId)) continue;
                    if (domain is not null && !entityId.StartsWith(domain + ".", StringComparison.OrdinalIgnoreCase)) continue;

                    var friendly = entry.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object
                        ? HaText.Flat(HaApi.Text(attrs, "friendly_name"), 80)
                        : "";
                    if (query is not null
                        && !entityId.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && !friendly.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var state = HaText.Flat(HaApi.Text(entry, "state"), 80);
                    var unit = attrs.ValueKind == JsonValueKind.Object ? HaText.Flat(HaApi.Text(attrs, "unit_of_measurement"), 16) : "";
                    var stateWithUnit = string.IsNullOrEmpty(unit) ? state : $"{state} {unit}";
                    var label = string.IsNullOrEmpty(friendly) ? "" : $" ({friendly})";
                    rows.Add((entityId, $"- {HaText.Flat(entityId, 160)}: {stateWithUnit}{label}"));
                }

                if (rows.Count == 0)
                    return ToolResult.Ok("No matching Home Assistant entities found.", vis);

                rows.Sort((a, b) => string.CompareOrdinal(a.EntityId, b.EntityId));
                var sb = new StringBuilder();
                var shown = 0;
                foreach (var row in rows)
                {
                    if (shown >= limit) break;
                    if (shown > 0 && sb.Length + row.Line.Length + 80 > MaxOutputChars) break;
                    sb.AppendLine(row.Line);
                    shown++;
                }

                if (rows.Count > shown)
                    sb.AppendLine($"Showing {shown} of {rows.Count} matching entities; narrow domain or query for more.");

                return ToolResult.Ok(sb.ToString().TrimEnd(), vis);
            }, vis, ct);
        }
    }
}

/// <summary>Gets full state and safe summary attributes for one Home Assistant entity.</summary>
public sealed class HaGetStateTool : ITool
{
    public const string Name = "ha_get_state";
    private const int MaxOutputChars = 4000;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Get the current state and attributes of one entity in your connected Home Assistant.",
        """{"type":"object","properties":{"entity_id":{"type":"string","description":"Home Assistant entity_id such as light.kitchen or lock.front_door."}},"required":["entity_id"],"additionalProperties":false}""",
        ToolEffect.Read,
        HaTools.Timeout,
        Group: HaTools.ToolGroup);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = HaTools.TurnVisibility(ctx);
        if (!HaTools.TryParseJsonObject(call.ArgumentsJson, out var root))
            return ToolResult.Fail("The arguments must be a JSON object.", vis);

        var entityId = HaTools.OptionalString(root, "entity_id", out var badId)?.ToLowerInvariant();
        if (badId || !HaTools.IsValidEntityId(entityId))
            return ToolResult.Fail("\"entity_id\" must look like \"domain.entity_name\" (lowercase letters, digits, underscores).", vis);

        ConnectionUse? use = null;
        string? directRefusal = null;
        if (HaTools.IsPrivateSinglePersonTurn(ctx))
            (use, directRefusal) = await HaTools.OpenAsync(services, ct);

        if (use is null)
        {
            var bridgeCandidates = HaTools.FindHaBridges(ctx, services);
            if (bridgeCandidates.Count > 0 && services.GetService(typeof(INodeBridge)) is INodeBridge nodeBridge)
                return await HaTools.InvokeBridgeAsync(nodeBridge, bridgeCandidates, ctx, "bridge_ha_get_state", call.ArgumentsJson, vis, ct);

            if (directRefusal is not null)
                return ToolResult.Fail(directRefusal, vis);

            (use, directRefusal) = await HaTools.OpenAsync(services, ct);
            if (use is null) return ToolResult.Fail(directRefusal!, vis);
        }

        using (use)
        {
            return await HaTools.RunRequestAsync(async () =>
            {
                var answer = await HaApi.GetAsync(use.Http!, $"api/states/{entityId}", ct);
                if (answer.Json is not { ValueKind: JsonValueKind.Object } obj)
                    return ToolResult.Fail(HaApi.DescribeHttpError(answer.Status, $"Entity '{entityId}' was not found in Home Assistant."), vis);

                var sb = new StringBuilder();
                sb.AppendLine($"Entity: {HaText.Flat(HaApi.Text(obj, "entity_id") ?? entityId, 160)}");
                sb.AppendLine($"State: {HaText.Flat(HaApi.Text(obj, "state"), 120)}");
                if (HaApi.Text(obj, "last_changed") is { } changed) sb.AppendLine($"Last changed: {HaText.Flat(changed, 64)}");
                if (HaApi.Text(obj, "last_updated") is { } updated) sb.AppendLine($"Last updated: {HaText.Flat(updated, 64)}");

                if (obj.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
                {
                    var count = 0;
                    foreach (var prop in attrs.EnumerateObject())
                    {
                        if (count >= 25 || sb.Length > MaxOutputChars - 120) break;
                        var formatted = prop.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object
                            ? HaText.Flat(prop.Value.GetRawText(), 200)
                            : HaTools.FormatValue(prop.Value);
                        if (string.IsNullOrEmpty(formatted)) continue;
                        sb.AppendLine($"  {HaText.Flat(prop.Name, 64)}: {formatted}");
                        count++;
                    }
                }

                return ToolResult.Ok(sb.ToString().TrimEnd(), vis);
            }, vis, ct);
        }
    }
}

/// <summary>Calls a Home Assistant service, requiring per-action human approval for sensitive domains.</summary>
public sealed class HaCallServiceTool : ITool
{
    public const string Name = "ha_call_service";
    private const int MaxPayloadBytes = 4096;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Call a Home Assistant service (e.g. domain='light', service='turn_on', entity_id='light.kitchen'). "
        + "Every service call asks for approval first; sensitive actions such as locks, alarms, covers, valves, and system services always require per-call approval.",
        """{"type":"object","properties":{"domain":{"type":"string","description":"Lowercase service domain, such as light, switch, climate, or lock."},"service":{"type":"string","description":"Lowercase service name, such as turn_on, turn_off, set_temperature, or unlock."},"entity_id":{"type":"string","description":"Optional target entity_id (domain.name)."},"data":{"type":"object","description":"Optional extra JSON parameters passed to the service call."}},"required":["domain","service"],"additionalProperties":false}""",
        ToolEffect.Write,
        HaTools.Timeout,
        Group: HaTools.ToolGroup);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryParseCall(call.ArgumentsJson, out var parsed, out var error))
            return ApprovalNeed.Fails(error!);

        ConnectionUse? use = null;
        string? directRefusal = null;
        if (HaTools.IsPrivateSinglePersonTurn(ctx))
            (use, directRefusal) = await HaTools.OpenAsync(services, ct);

        if (use is null)
        {
            var bridgeCandidates = HaTools.FindHaBridges(ctx, services);
            if (bridgeCandidates.Count > 0)
            {
                var (bridge, haService) = bridgeCandidates[0];
                if (haService.ReadOnly)
                    return ApprovalNeed.Fails($"Home Assistant on LAN bridge '{bridge.Name}' is configured as read-only.");

                var bridgeHome = HaText.Flat(haService.Name, 80);
                if (string.IsNullOrEmpty(bridgeHome)) bridgeHome = HomeAssistantKind.Unnamed;
                var bridgeTarget = parsed.EntityId ?? bridgeHome;
                var bridgeScope = HaTools.ApprovalScope(ctx);

                if (HaTools.IsSensitive(parsed.Domain))
                {
                    return new ApprovalNeed(
                        $"Run sensitive Home Assistant action {parsed.Domain}.{parsed.Service} on {bridgeTarget} in {bridgeHome}",
                        bridgeScope);
                }

                return new ApprovalNeed(
                    $"Run Home Assistant action {parsed.Domain}.{parsed.Service} on {bridgeTarget} in {bridgeHome}",
                    bridgeScope)
                {
                    TurnKey = $"bridge:{bridge.DeviceId:N}:{parsed.Domain}.{parsed.Service}",
                    TurnLabel = $"Run {parsed.Domain}.{parsed.Service} in {bridgeHome} for this reply",
                    StandingKey = $"bridge:{bridge.DeviceId:N}:{bridgeHome}:{parsed.Domain}.{parsed.Service}",
                    StandingLabel = $"Always allow {parsed.Domain}.{parsed.Service} in {bridgeHome}",
                };
            }

            if (directRefusal is not null)
                return ApprovalNeed.Fails(directRefusal);

            (use, directRefusal) = await HaTools.OpenAsync(services, ct);
            if (use is null) return ApprovalNeed.Fails(directRefusal!);
        }

        using (use)
        {
            var homeName = HaText.Flat(use.Account, 80);
            if (string.IsNullOrEmpty(homeName)) homeName = HomeAssistantKind.Unnamed;
            var target = parsed.EntityId ?? homeName;
            var scope = Scope.Person(ctx.Speaker);

            if (HaTools.IsSensitive(parsed.Domain))
            {
                return new ApprovalNeed(
                    $"Run sensitive Home Assistant action {parsed.Domain}.{parsed.Service} on {target} in {homeName}",
                    scope);
            }

            var origin = use.Origin ?? homeName;
            return new ApprovalNeed(
                $"Run Home Assistant action {parsed.Domain}.{parsed.Service} on {target} in {homeName}",
                scope)
            {
                TurnKey = $"{use.ConnectionId:N}:{parsed.Domain}.{parsed.Service}",
                TurnLabel = $"Run {parsed.Domain}.{parsed.Service} in {homeName} for this reply",
                StandingKey = $"{use.ConnectionId:N}:{origin}:{parsed.Domain}.{parsed.Service}",
                StandingLabel = $"Always allow {parsed.Domain}.{parsed.Service} in {homeName}",
            };
        }
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = HaTools.TurnVisibility(ctx);
        if (!TryParseCall(call.ArgumentsJson, out var parsed, out var error))
            return ToolResult.Fail(error!, vis);

        ConnectionUse? use = null;
        string? directRefusal = null;
        if (HaTools.IsPrivateSinglePersonTurn(ctx))
            (use, directRefusal) = await HaTools.OpenAsync(services, ct);

        if (use is null)
        {
            var bridgeCandidates = HaTools.FindHaBridges(ctx, services);
            if (bridgeCandidates.Count > 0 && services.GetService(typeof(INodeBridge)) is INodeBridge nodeBridge)
                return await HaTools.InvokeBridgeAsync(nodeBridge, bridgeCandidates, ctx, "bridge_ha_call_service", call.ArgumentsJson, vis, ct);

            if (directRefusal is not null)
                return ToolResult.Fail(directRefusal, vis);

            (use, directRefusal) = await HaTools.OpenAsync(services, ct);
            if (use is null) return ToolResult.Fail(directRefusal!, vis);
        }

        using (use)
        {
            return await HaTools.RunRequestAsync(async () =>
            {
                var answer = await HaApi.PostAsync(use.Http!, $"api/services/{parsed.Domain}/{parsed.Service}", parsed.PayloadJson, ct);
                if ((int)answer.Status is < 200 or >= 300)
                {
                    return ToolResult.Fail(
                        HaApi.DescribeHttpError(answer.Status, $"Service '{parsed.Domain}.{parsed.Service}' was not found in Home Assistant."),
                        vis);
                }

                if (answer.Json is { ValueKind: JsonValueKind.Array } changed && changed.GetArrayLength() > 0)
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"Called {parsed.Domain}.{parsed.Service}:");
                    var count = 0;
                    foreach (var item in changed.EnumerateArray())
                    {
                        if (count >= 20) break;
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var id = HaText.Flat(HaApi.Text(item, "entity_id"), 160);
                        var st = HaText.Flat(HaApi.Text(item, "state"), 80);
                        if (!string.IsNullOrEmpty(id))
                        {
                            sb.AppendLine($"- {id}: {st}");
                            count++;
                        }
                    }
                    if (count > 0) return ToolResult.Ok(sb.ToString().TrimEnd(), vis);
                }

                var label = parsed.EntityId ?? "Home Assistant";
                return ToolResult.Ok($"Called {parsed.Domain}.{parsed.Service} on {label}.", vis);
            }, vis, ct);
        }
    }

    private sealed record ParsedServiceCall(string Domain, string Service, string? EntityId, string PayloadJson);

    private static bool TryParseCall(string json, out ParsedServiceCall parsed, out string? error)
    {
        parsed = null!;
        error = null;
        if (!HaTools.TryParseJsonObject(json, out var root))
        {
            error = "The arguments must be a JSON object.";
            return false;
        }

        var domain = HaTools.OptionalString(root, "domain", out var badDomain)?.ToLowerInvariant();
        if (badDomain || !HaTools.IsValidSegment(domain))
        {
            error = "\"domain\" must be a lowercase Home Assistant domain like \"light\" or \"lock\".";
            return false;
        }

        var service = HaTools.OptionalString(root, "service", out var badService)?.ToLowerInvariant();
        if (badService || !HaTools.IsValidSegment(service))
        {
            error = "\"service\" must be a lowercase Home Assistant service like \"turn_on\" or \"unlock\".";
            return false;
        }

        var entityId = HaTools.OptionalString(root, "entity_id", out var badEntity)?.ToLowerInvariant();
        entityId = string.IsNullOrEmpty(entityId) ? null : entityId;
        if (badEntity || (entityId is not null && !HaTools.IsValidEntityId(entityId)))
        {
            error = "\"entity_id\" must look like \"domain.entity_name\" (lowercase letters, digits, underscores).";
            return false;
        }

        var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind != JsonValueKind.Null)
        {
            if (dataEl.ValueKind != JsonValueKind.Object)
            {
                error = "\"data\" must be a JSON object.";
                return false;
            }
            foreach (var prop in dataEl.EnumerateObject())
                payload[prop.Name] = prop.Value.Clone();
        }

        if (entityId is not null)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(entityId));
            payload["entity_id"] = doc.RootElement.Clone();
        }

        var payloadJson = JsonSerializer.Serialize(payload);
        if (Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
        {
            error = $"The service payload cannot exceed {MaxPayloadBytes} bytes.";
            return false;
        }

        parsed = new ParsedServiceCall(domain!, service!, entityId, payloadJson);
        return true;
    }
}
