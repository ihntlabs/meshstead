using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>network_allow_endpoints</c>: proposes allowing one or more LAN (pinned) or external non-HTTPS (e.g. SSH <c>:22</c>,
/// Postgres <c>:5432</c>) <c>host:port</c> endpoints for the org so workspace commands can reach them through the egress gate.
/// Always requires an org admin caller and org-scoped admin approval (never auto-approved by Yolo, refused in scheduled jobs).
/// </summary>
public sealed class NetworkAllowEndpointsTool : ITool
{
    public const string Name = "network_allow_endpoints";
    public const int MaxPerCall = 25;
    public const int MaxNoteChars = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public ToolDefinition Definition { get; } = new(
        Name,
        "Proposes allowing one or more LAN or external non-HTTPS network endpoints (such as SSH on :22 or databases on :5432) "
        + "for this organization so commands in workspaces can reach them. Requires admin approval in chat.",
        """{"type":"object","properties":{"endpoints":{"type":"array","items":{"type":"string"},"description":"List of host:port entries (for example [\"10.0.0.12:22\", \"db.example.com:5432\"]), or bare hosts/IPs when default_port is provided."},"default_port":{"type":"integer","minimum":1,"maximum":65535,"description":"Optional default port when entries omit :port (for example 22 for SSH hosts)."},"note":{"type":"string","description":"Short note shown on the approval card explaining what these hosts are for."}},"required":["endpoints"]}""",
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: ToolGroups.Workspace);

    private sealed record PlannedEndpoint(
        string Display,
        InternalDestination? ToInsert,
        bool IsPublic,
        bool AlreadyAllowed);

    private sealed record Plan(
        IReadOnlyList<PlannedEndpoint> Endpoints,
        string? Note);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAndPlanAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        var pending = plan!.Endpoints.Where(e => !e.AlreadyAllowed).ToList();
        if (pending.Count == 0)
            return null;

        var lines = new List<string>(pending.Count + 2)
        {
            pending.Count == 1
                ? "Allow network endpoint for workspace commands:"
                : $"Allow {pending.Count} network endpoints for workspace commands:",
        };
        foreach (var item in pending)
        {
            var detail = item.IsPublic
                ? "External public host"
                : $"LAN, pinned to {string.Join(", ", item.ToInsert!.Addresses)}";
            lines.Add($"- {item.Display} ({detail})");
        }
        if (!string.IsNullOrEmpty(plan.Note))
            lines.Add($"Note: {plan.Note}");

        return new ApprovalNeed(string.Join("\n", lines), Scope.Org(ctx.Org));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Workspaces.For(ctx).Scope);
        var (plan, failure) = await ValidateAndPlanAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var added = new List<object>();
        var alreadyAllowed = new List<string>();
        var toInsert = new List<InternalDestination>();
        var audits = new List<DestinationAudit>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

        foreach (var item in plan!.Endpoints)
        {
            if (item.AlreadyAllowed || item.ToInsert is null)
            {
                alreadyAllowed.Add(item.Display);
                continue;
            }
            toInsert.Add(item.ToInsert);
            audits.Add(DestinationAudit.Of(
                ctx.Org.Value,
                DestinationAuditKind.Allowed,
                ctx.Speaker.Value,
                item.ToInsert.Host,
                item.ToInsert.Port,
                now));
            added.Add(new
            {
                endpoint = item.Display,
                kind = item.IsPublic ? "public" : "lan",
                addresses = item.IsPublic ? null : item.ToInsert.Addresses,
            });
        }

        if (toInsert.Count > 0)
        {
            var db = services.GetRequiredService<IDocumentStore>();
            await using var session = db.LightweightSession();
            foreach (var dest in toInsert) session.Insert(dest);
            foreach (var audit in audits) session.Insert(audit);
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (Exception e) when (StoreRaces.IsUniqueViolationOn(e, InternalDestinations.UniqueIndex))
            {
                // Concurrent allow on the same org/host/port; report as already present cleanly.
                var destinations = services.GetRequiredService<InternalDestinations>();
                var refreshed = (await destinations.ListAsync(ctx.Org, ct))
                    .Select(d => $"{d.Host}:{d.Port}")
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var d in toInsert)
                {
                    var key = $"{d.Host}:{d.Port}";
                    if (refreshed.Contains(key) && !alreadyAllowed.Contains(key))
                        alreadyAllowed.Add(key);
                }
            }
        }

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            added,
            already_allowed = alreadyAllowed,
        }, JsonOptions), vis);
    }

    private static async Task<(Plan? Plan, string? Failure)> ValidateAndPlanAsync(
        string argumentsJson,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        if (ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Job))
            return (null, "Scheduled jobs cannot change network destinations.");

        var db = services.GetRequiredService<IDocumentStore>();
        await using (var q = db.QuerySession())
        {
            var person = await q.LoadAsync<Person>(ctx.Speaker.Value, ct);
            if (person is null || person.OrgId != ctx.Org.Value || person.Role != OrgRole.Admin)
                return (null, "Only an org admin can allow network destinations.");
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (null, "Tool arguments must be a JSON object.");
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return (null, "Tool arguments were not valid JSON.");
        }

        int? defaultPort = null;
        if (root.TryGetProperty("default_port", out var dpEl) && dpEl.ValueKind != JsonValueKind.Null)
        {
            if (dpEl.ValueKind != JsonValueKind.Number || !dpEl.TryGetInt32(out var dpVal) || dpVal is < 1 or > 65535)
                return (null, "Parameter \"default_port\" must be an integer between 1 and 65535.");
            defaultPort = dpVal;
        }

        string? note = null;
        if (root.TryGetProperty("note", out var noteEl) && noteEl.ValueKind != JsonValueKind.Null)
        {
            if (noteEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"note\" must be a string.");
            var trimmedNote = noteEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(trimmedNote))
            {
                if (trimmedNote.Length > MaxNoteChars)
                    return (null, $"Parameter \"note\" must be at most {MaxNoteChars} characters.");
                note = trimmedNote;
            }
        }

        if (!root.TryGetProperty("endpoints", out var listEl) || listEl.ValueKind != JsonValueKind.Array)
            return (null, "Parameter \"endpoints\" must be a non-empty array of host:port strings.");

        var rawItems = new List<string>();
        foreach (var item in listEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return (null, "Every entry in \"endpoints\" must be a string.");
            var s = item.GetString();
            if (!string.IsNullOrWhiteSpace(s))
                rawItems.Add(s);
        }

        if (rawItems.Count == 0)
            return (null, "Give at least one endpoint in \"endpoints\".");
        if (rawItems.Count > MaxPerCall)
            return (null, $"Propose at most {MaxPerCall} endpoints at a time.");

        var parsed = new List<(string Host, int Port)>();
        var seen = new HashSet<(string Host, int Port)>();
        foreach (var raw in rawItems)
        {
            if (!NetworkEndpointHelper.TryParseEndpoint(raw, defaultPort, out var host, out var port, out var parseErr))
                return (null, parseErr);
            if (seen.Add((host, port)))
                parsed.Add((host, port));
        }

        var destinations = services.GetRequiredService<InternalDestinations>();
        var resolver = services.GetRequiredService<IHostResolver>();
        var floor = services.GetRequiredService<GuardFloor>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

        var existing = (await destinations.ListAsync(ctx.Org, ct))
            .Select(d => (d.Host, d.Port))
            .ToHashSet();

        var planned = new List<PlannedEndpoint>(parsed.Count);
        foreach (var (host, port) in parsed)
        {
            var display = $"{host}:{port}";
            if (existing.Contains((host, port)))
            {
                planned.Add(new PlannedEndpoint(display, null, false, AlreadyAllowed: true));
                continue;
            }

            var built = await NetworkEndpointHelper.ResolveAndBuildAsync(
                ctx.Org.Value, host, port, ctx.Speaker.Value, now, ctx.Thread.Value, resolver, floor, ct);
            if (built.Error is not null || built.Destination is null)
                return (null, built.Error ?? $"Could not allow {display}.");

            planned.Add(new PlannedEndpoint(display, built.Destination, built.IsPublic, AlreadyAllowed: false));
        }

        return (new Plan(planned, note), null);
    }
}
