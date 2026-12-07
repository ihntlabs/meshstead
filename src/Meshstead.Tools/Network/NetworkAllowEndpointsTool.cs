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
        + "for this organization so commands in workspaces can reach them. Supports optional SSH host aliases, default SSH users, "
        + "notes, and explicit self-host opt-in (allow_self_host). Requires admin approval in chat.",
        """{"type":"object","properties":{"endpoints":{"type":"array","items":{"type":"string"},"description":"List of host:port entries (for example [\"10.0.0.12:22\", \"db.example.com:5432\"]), or bare hosts/IPs when default_port is provided."},"hosts":{"type":"array","description":"Optional structured host entries with per-host alias, ssh_user, ssh_key, and notes.","items":{"type":"object","properties":{"endpoint":{"type":"string"},"alias":{"type":"string"},"ssh_user":{"type":"string"},"ssh_key":{"type":"string"},"notes":{"type":"string"}},"required":["endpoint"]}},"default_port":{"type":"integer","minimum":1,"maximum":65535,"description":"Optional default port when entries omit :port (for example 22 for SSH hosts)."},"alias":{"type":"string","description":"Optional short SSH host alias (only when proposing a single entry via endpoints)."},"ssh_user":{"type":"string","description":"Optional default SSH username applied to entries without their own ssh_user."},"ssh_key":{"type":"string","description":"Optional saved SSH key secret name mapped to these hosts (for example HOMELAB_SSH)."},"allow_self_host":{"type":"boolean","description":"Set true to explicitly opt in to allowing connections to this Meshstead server's own IP address."},"note":{"type":"string","description":"Short note shown on the approval card explaining what these hosts are for."}}}""",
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
            var d = item.ToInsert!;
            var baseDetail = d.AllowSelfHost
                ? $"THIS MESHSTEAD SERVER — self-host opt-in, pinned to {string.Join(", ", d.Addresses)}"
                : item.IsPublic
                    ? "External public host"
                    : $"LAN, pinned to {string.Join(", ", d.Addresses)}";
            var extras = new List<string>();
            if (!string.IsNullOrWhiteSpace(d.Alias)) extras.Add($"alias: {d.Alias}");
            if (!string.IsNullOrWhiteSpace(d.SshUser)) extras.Add($"user: {d.SshUser}");
            if (!string.IsNullOrWhiteSpace(d.SshKey)) extras.Add($"key: {d.SshKey}");
            if (!string.IsNullOrWhiteSpace(d.Notes)) extras.Add(d.Notes);
            var suffix = extras.Count > 0 ? $" [{string.Join("; ", extras)}]" : "";
            lines.Add($"- {item.Display} ({baseDetail}){suffix}");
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
                addresses = item.IsPublic && !item.ToInsert.AllowSelfHost ? null : item.ToInsert.Addresses,
                alias = item.ToInsert.Alias,
                ssh_user = item.ToInsert.SshUser,
                ssh_key = item.ToInsert.SshKey,
                notes = item.ToInsert.Notes,
                allow_self_host = item.ToInsert.AllowSelfHost ? (bool?)true : null,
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

        var allowSelfHost = false;
        if (root.TryGetProperty("allow_self_host", out var selfEl) && selfEl.ValueKind != JsonValueKind.Null)
        {
            if (selfEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return (null, "Parameter \"allow_self_host\" must be true or false.");
            allowSelfHost = selfEl.GetBoolean();
        }

        string? topAlias = null;
        if (root.TryGetProperty("alias", out var aliasEl) && aliasEl.ValueKind != JsonValueKind.Null)
        {
            if (aliasEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"alias\" must be a string.");
            if (!NetworkEndpointHelper.TryNormalizeAlias(aliasEl.GetString(), out topAlias, out var aliasErr))
                return (null, aliasErr);
        }

        string? topSshUser = null;
        if (root.TryGetProperty("ssh_user", out var userEl) && userEl.ValueKind != JsonValueKind.Null)
        {
            if (userEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"ssh_user\" must be a string.");
            if (!NetworkEndpointHelper.TryNormalizeSshUser(userEl.GetString(), out topSshUser, out var userErr))
                return (null, userErr);
        }

        string? topSshKey = null;
        if (root.TryGetProperty("ssh_key", out var keyEl) && keyEl.ValueKind != JsonValueKind.Null)
        {
            if (keyEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"ssh_key\" must be a string.");
            if (!NetworkEndpointHelper.TryNormalizeSshKey(keyEl.GetString(), out topSshKey, out var keyErr))
                return (null, keyErr);
        }

        var rawSpecs = new List<(string Endpoint, string? Alias, string? SshUser, string? SshKey, string? Notes)>();
        if (root.TryGetProperty("hosts", out var hostsEl) && hostsEl.ValueKind != JsonValueKind.Null)
        {
            if (hostsEl.ValueKind != JsonValueKind.Array)
                return (null, "Parameter \"hosts\" must be an array of host objects.");
            foreach (var h in hostsEl.EnumerateArray())
            {
                if (h.ValueKind != JsonValueKind.Object)
                    return (null, "Every entry in \"hosts\" must be an object with \"endpoint\".");
                if (!h.TryGetProperty("endpoint", out var epEl) || epEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(epEl.GetString()))
                    return (null, "Every entry in \"hosts\" must have a non-empty \"endpoint\" string.");
                string? itemAlias = null;
                if (h.TryGetProperty("alias", out var ha) && ha.ValueKind != JsonValueKind.Null)
                {
                    if (ha.ValueKind != JsonValueKind.String) return (null, "Host \"alias\" must be a string.");
                    if (!NetworkEndpointHelper.TryNormalizeAlias(ha.GetString(), out itemAlias, out var err)) return (null, err);
                }
                string? itemUser = topSshUser;
                if (h.TryGetProperty("ssh_user", out var hu) && hu.ValueKind != JsonValueKind.Null)
                {
                    if (hu.ValueKind != JsonValueKind.String) return (null, "Host \"ssh_user\" must be a string.");
                    if (!NetworkEndpointHelper.TryNormalizeSshUser(hu.GetString(), out itemUser, out var err)) return (null, err);
                    itemUser ??= topSshUser;
                }
                string? itemKey = topSshKey;
                if (h.TryGetProperty("ssh_key", out var hk) && hk.ValueKind != JsonValueKind.Null)
                {
                    if (hk.ValueKind != JsonValueKind.String) return (null, "Host \"ssh_key\" must be a string.");
                    if (!NetworkEndpointHelper.TryNormalizeSshKey(hk.GetString(), out itemKey, out var err)) return (null, err);
                    itemKey ??= topSshKey;
                }
                string? itemNotes = null;
                if (h.TryGetProperty("notes", out var hn) && hn.ValueKind != JsonValueKind.Null)
                {
                    if (hn.ValueKind != JsonValueKind.String) return (null, "Host \"notes\" must be a string.");
                    if (!NetworkEndpointHelper.TryNormalizeNotes(hn.GetString(), out itemNotes, out var err)) return (null, err);
                }
                rawSpecs.Add((epEl.GetString()!, itemAlias, itemUser, itemKey, itemNotes));
            }
        }

        if (root.TryGetProperty("endpoints", out var listEl) && listEl.ValueKind != JsonValueKind.Null)
        {
            if (listEl.ValueKind != JsonValueKind.Array)
                return (null, "Parameter \"endpoints\" must be an array of host:port strings.");
            var epItems = new List<string>();
            foreach (var item in listEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    return (null, "Every entry in \"endpoints\" must be a string.");
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    epItems.Add(s);
            }
            if (topAlias is not null && epItems.Count > 1)
                return (null, "Parameter \"alias\" can only be used with a single endpoint; use \"hosts\" for per-host aliases.");
            foreach (var ep in epItems)
                rawSpecs.Add((ep, topAlias, topSshUser, topSshKey, note));
        }

        if (rawSpecs.Count == 0)
            return (null, "Give at least one endpoint in \"endpoints\" or \"hosts\".");
        if (rawSpecs.Count > MaxPerCall)
            return (null, $"Propose at most {MaxPerCall} endpoints at a time.");

        var parsed = new List<(string Host, int Port, string? Alias, string? SshUser, string? SshKey, string? Notes)>();
        var seen = new HashSet<(string Host, int Port)>();
        foreach (var spec in rawSpecs)
        {
            if (!NetworkEndpointHelper.TryParseEndpoint(spec.Endpoint, defaultPort, out var host, out var port, out var parseErr))
                return (null, parseErr);
            if (seen.Add((host, port)))
                parsed.Add((host, port, spec.Alias, spec.SshUser, spec.SshKey, spec.Notes));
        }

        var destinations = services.GetRequiredService<InternalDestinations>();
        var resolver = services.GetRequiredService<IHostResolver>();
        var floor = services.GetRequiredService<GuardFloor>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

        var existing = (await destinations.ListAsync(ctx.Org, ct))
            .Select(d => (d.Host, d.Port))
            .ToHashSet();

        var planned = new List<PlannedEndpoint>(parsed.Count);
        foreach (var (host, port, itemAlias, itemUser, itemKey, itemNotes) in parsed)
        {
            var display = $"{host}:{port}";
            if (existing.Contains((host, port)))
            {
                planned.Add(new PlannedEndpoint(display, null, false, AlreadyAllowed: true));
                continue;
            }

            var built = await NetworkEndpointHelper.ResolveAndBuildAsync(
                ctx.Org.Value, host, port, ctx.Speaker.Value, now, ctx.Thread.Value, resolver, floor, ct,
                allowSelfHost: allowSelfHost, alias: itemAlias, sshUser: itemUser, notes: itemNotes, sshKey: itemKey);
            if (built.Error is not null || built.Destination is null)
                return (null, built.Error ?? $"Could not allow {display}.");

            planned.Add(new PlannedEndpoint(display, built.Destination, built.IsPublic, AlreadyAllowed: false));
        }

        return (new Plan(planned, note), null);
    }
}
