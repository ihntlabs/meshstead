using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.BrowserProfiles;
using Meshstead.Jobs;
using Meshstead.Rooms;
using Meshstead.Tools.Mcp;
using Meshstead.Tools.Vault;

namespace Meshstead.Tools.BrowserProfiles;

public sealed record BrowserHydrationResult(
    bool Hydrated,
    bool AlreadyHydrated,
    int CookieCount,
    int OriginCount,
    string? Error);

public sealed record BrowserSnapshotResult(
    bool Succeeded,
    PreparedBrowserProfileUpsert? Prepared,
    string? Error);

/// <summary>
/// Enforces Wall 1 audience scoping and Wall 2 pure in-memory Playwright <c>BrowserContext</c> hydration and
/// snapshot over <see cref="IMcpStdioClient"/>. Zero cookies or storage files are ever written to <c>/workspace</c>
/// or <c>/tmp</c>.
/// </summary>
public sealed class BrowserProfileSessionManager(
    BrowserProfileStore profiles,
    IMcpStdioClient stdioClient,
    TimeProvider timeProvider)
{
    private static readonly IReadOnlyDictionary<string, string> EmptyEnv =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Wall 1 scope resolver: returns a durable scope ONLY for an active private 1:1 chat with one agent,
    /// or a single private scheduled job (<c>job.TargetRoomId is null</c>) with single audience.
    /// Shared rooms, direct chats, shared-room jobs, malformed job initiators, and multi-audience turns return <c>null</c>.
    /// </summary>
    public static async Task<BrowserProfileScope?> ResolveScopeAsync(
        IQuerySession q,
        TurnContext ctx,
        CancellationToken ct)
    {
        if (ctx.Audience.Count != 1 || !ctx.Audience.Contains(ctx.Speaker))
            return null;

        var room = await q.LoadAsync<Room>(ctx.Room.Value, ct);
        if (room is null || room.ArchivedAt is not null || room.Gone || room.OrgId != ctx.Org.Value)
            return null;

        if (room.Kind != RoomKind.Private)
            return null;

        if (Initiators.ByJob(ctx.InitiatedBy))
        {
            if (Initiators.JobOf(ctx.InitiatedBy) is not { } jobId)
                return null;

            var job = await JobStore.OwnedAsync(q, jobId, ctx.Speaker.Value, ctx.Org.Value, ct);
            if (job is null || job.TargetRoomId is not null)
                return null;

            if (!string.Equals(job.Agent, ctx.Agent.Value, StringComparison.Ordinal))
                return null;

            return BrowserProfileScope.Job(ctx.Org.Value, ctx.Speaker.Value, ctx.Agent.Value, jobId);
        }

        if (room.People.Count != 1 || room.People[0] != ctx.Speaker.Value)
            return null;

        if (!room.Agents.Contains(ctx.Agent.Value, StringComparer.Ordinal))
            return null;

        return BrowserProfileScope.Personal(ctx.Org.Value, ctx.Speaker.Value, ctx.Agent.Value);
    }

    public async Task<BrowserHydrationResult> EnsureHydratedAsync(
        BrowserProfileScope scope,
        RoomId roomId,
        string workspaceKey,
        CancellationToken ct)
    {
        var profile = await profiles.FindByScopeAsync(scope, ct);
        if (profile is null)
            return new BrowserHydrationResult(false, false, 0, 0, null);

        var stateJson = await profiles.OpenStateAsync(profile, ct);
        if (string.IsNullOrEmpty(stateJson))
            return new BrowserHydrationResult(false, false, 0, 0, "Saved browser profile could not be opened.");

        var rev = $"{profile.Id:N}:{profile.UpdatedAt.ToUnixTimeMilliseconds()}";
        string argsJson;
        try
        {
            argsJson = BuildHydrationArgumentsJson(stateJson, rev);
        }
        catch (JsonException)
        {
            return new BrowserHydrationResult(false, false, 0, 0, "Saved browser profile payload was invalid.");
        }

        var server = BrowserTool.ServerFor(new OrgId(scope.OrgId), scope);
        var (ok, cleaned, _) = await InvokeRunCodeAsync(
            stdioClient,
            new OrgId(scope.OrgId),
            roomId,
            server,
            argsJson,
            workspaceKey,
            ct);

        if (!ok)
        {
            // Never echo raw Playwright args, code, or cookie errors back to transcripts or logs.
            return new BrowserHydrationResult(false, false, 0, 0, "Could not hydrate saved browser profile into the browser session.");
        }

        var (already, cookies, origins) = ParseHydrationResponse(cleaned);
        return new BrowserHydrationResult(true, already, cookies, origins, null);
    }

    public async Task<BrowserSnapshotResult> SnapshotAndPrepareUpsertAsync(
        BrowserProfileScope scope,
        RoomId roomId,
        string workspaceKey,
        CancellationToken ct)
    {
        var server = BrowserTool.ServerFor(new OrgId(scope.OrgId), scope);
        var argsJson = BuildSnapshotArgumentsJson();

        var (ok, cleaned, error) = await InvokeRunCodeAsync(
            stdioClient,
            new OrgId(scope.OrgId),
            roomId,
            server,
            argsJson,
            workspaceKey,
            ct);

        if (!ok)
            return new BrowserSnapshotResult(false, null, error ?? "Could not snapshot the live browser session.");

        if (!TryExtractSnapshotState(cleaned, out var stateJson, out var domains, out var cookieCount, out var originCount, out var parseError))
            return new BrowserSnapshotResult(false, null, parseError);

        var plainBytes = Encoding.UTF8.GetBytes(stateJson);
        try
        {
            if (plainBytes.Length > BrowserProfileLimits.MaxStorageStateBytes)
            {
                return new BrowserSnapshotResult(
                    false,
                    null,
                    $"Browser session state ({plainBytes.Length} bytes) exceeds the {BrowserProfileLimits.MaxStorageStateBytes}-byte limit.");
            }

            var earlier = await profiles.FindByScopeAsync(scope, ct);
            var prepared = profiles.PrepareUpsert(
                scope,
                earlier,
                stateJson,
                domains,
                cookieCount,
                originCount,
                timeProvider.GetUtcNow());
            return new BrowserSnapshotResult(true, prepared, null);
        }
        catch (InvalidOperationException ex)
        {
            return new BrowserSnapshotResult(false, null, ex.Message);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public async Task ClearContextAsync(
        BrowserProfileScope scope,
        RoomId roomId,
        string workspaceKey,
        CancellationToken ct)
    {
        var server = BrowserTool.ServerFor(new OrgId(scope.OrgId), scope);
        var argsJson = BuildClearContextArgumentsJson();
        try
        {
            await InvokeRunCodeAsync(
                stdioClient,
                new OrgId(scope.OrgId),
                roomId,
                server,
                argsJson,
                workspaceKey,
                ct);
        }
        catch
        {
            // Best-effort clear when clearing/deleting a profile whose sandbox daemon may not be running.
        }
    }

    internal static string BuildHydrationArgumentsJson(string storageStateJson, string revision)
    {
        // Validate JSON before embedding as a JS object literal to prevent injection.
        using var doc = JsonDocument.Parse(storageStateJson);
        var safeStateLiteral = doc.RootElement.GetRawText();
        var revJson = JsonSerializer.Serialize(revision, JsonOptions);

        var code = $$"""
            async (page) => {
              const ctx = page.context();
              const rev = {{revJson}};
              if (ctx.__meshsteadHydratedRev === rev) {
                return { ok: true, already: true, cookies: 0, origins: 0 };
              }
              const state = {{safeStateLiteral}};
              const cookies = Array.isArray(state?.cookies) ? state.cookies : [];
              if (cookies.length > 0) {
                await ctx.addCookies(cookies);
              }
              const origins = Array.isArray(state?.origins) ? state.origins : [];
              if (origins.length > 0) {
                const originMap = {};
                for (const o of origins) {
                  if (o && typeof o.origin === 'string' && Array.isArray(o.localStorage)) {
                    originMap[o.origin] = o.localStorage;
                  }
                }
                const applyStorage = ({ rev: r, map }) => {
                  try {
                    const entries = map[window.location.origin];
                    if (!Array.isArray(entries)) return;
                    const guardKey = `__meshstead_ls_hydrated_${r}__`;
                    if (window.sessionStorage.getItem(guardKey) === '1') return;
                    window.sessionStorage.setItem(guardKey, '1');
                    for (const item of entries) {
                      if (item && typeof item.name === 'string' && typeof item.value === 'string') {
                        window.localStorage.setItem(item.name, item.value);
                      }
                    }
                  } catch {}
                };
                await ctx.addInitScript(applyStorage, { rev, map: originMap });
                for (const p of ctx.pages()) {
                  try { await p.evaluate(applyStorage, { rev, map: originMap }); } catch {}
                }
              }
              ctx.__meshsteadHydratedRev = rev;
              return { ok: true, already: false, cookies: cookies.length, origins: origins.length };
            }
            """;

        return JsonSerializer.Serialize(new { code }, JsonOptions);
    }

    internal static string BuildSnapshotArgumentsJson()
    {
        const string code = """
            async (page) => {
              const state = await page.context().storageState();
              return { ok: true, state };
            }
            """;
        return JsonSerializer.Serialize(new { code }, JsonOptions);
    }

    internal static string BuildClearContextArgumentsJson()
    {
        const string code = """
            async (page) => {
              const ctx = page.context();
              await ctx.clearCookies();
              delete ctx.__meshsteadHydratedRev;
              for (const p of ctx.pages()) {
                try {
                  await p.evaluate(() => {
                    try { window.localStorage.clear(); } catch {}
                    try { window.sessionStorage.clear(); } catch {}
                  });
                } catch {}
              }
              return { ok: true };
            }
            """;
        return JsonSerializer.Serialize(new { code }, JsonOptions);
    }

    internal static string StripPlaywrightOutput(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "";
        var text = content;
        var ranCodeIdx = text.IndexOf("### Ran Playwright code", StringComparison.OrdinalIgnoreCase);
        if (ranCodeIdx >= 0)
            text = text[..ranCodeIdx].Trim();
        if (text.StartsWith("### Result", StringComparison.OrdinalIgnoreCase))
            text = text["### Result".Length..].Trim();
        return text;
    }

    internal static bool TryExtractSnapshotState(
        string cleanedText,
        out string stateJson,
        out List<string> domains,
        out int cookieCount,
        out int originCount,
        out string? error)
    {
        stateJson = "";
        domains = [];
        cookieCount = 0;
        originCount = 0;
        error = null;

        if (string.IsNullOrWhiteSpace(cleanedText))
        {
            error = "Browser returned an empty snapshot.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(cleanedText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Browser snapshot response was not a JSON object.";
                return false;
            }

            if (!root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True)
            {
                error = root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                    ? errEl.GetString()
                    : "Browser snapshot failed.";
                return false;
            }

            if (!root.TryGetProperty("state", out var stateEl) || stateEl.ValueKind != JsonValueKind.Object)
            {
                error = "Browser snapshot response did not include storageState.";
                return false;
            }

            stateJson = stateEl.GetRawText();
            var domainSet = new HashSet<string>(StringComparer.Ordinal);

            if (stateEl.TryGetProperty("cookies", out var cookiesEl) && cookiesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cookie in cookiesEl.EnumerateArray())
                {
                    cookieCount++;
                    if (cookie.ValueKind == JsonValueKind.Object
                        && cookie.TryGetProperty("domain", out var domEl)
                        && domEl.ValueKind == JsonValueKind.String)
                    {
                        var normalized = domEl.GetString()?.Trim().TrimStart('.').ToLowerInvariant();
                        if (!string.IsNullOrEmpty(normalized))
                            domainSet.Add(normalized);
                    }
                }
            }

            if (stateEl.TryGetProperty("origins", out var originsEl) && originsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var origin in originsEl.EnumerateArray())
                {
                    originCount++;
                    if (origin.ValueKind == JsonValueKind.Object
                        && origin.TryGetProperty("origin", out var origEl)
                        && origEl.ValueKind == JsonValueKind.String
                        && Uri.TryCreate(origEl.GetString(), UriKind.Absolute, out var uri))
                    {
                        var host = uri.IdnHost.Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(host))
                            domainSet.Add(host);
                    }
                }
            }

            domains = [.. domainSet.OrderBy(d => d, StringComparer.Ordinal).Take(BrowserProfileLimits.MaxDomains)];
            return true;
        }
        catch (JsonException)
        {
            error = "Browser snapshot response was not valid JSON.";
            return false;
        }
    }

    internal static async Task<(bool Ok, string Cleaned, string? Error)> InvokeRunCodeAsync(
        IMcpStdioClient stdioClient,
        OrgId org,
        RoomId roomId,
        Meshstead.Mcp.McpServer server,
        string argsJson,
        string workspaceKey,
        CancellationToken ct)
    {
        string[] candidates = [McpVaultFillBridge.RunCodeUnsafeTool, McpVaultFillBridge.RunCodeTool];
        for (var i = 0; i < candidates.Length; i++)
        {
            var remoteTool = candidates[i];
            var hasFallback = i + 1 < candidates.Length;
            try
            {
                var result = await stdioClient.CallToolAsync(
                    org,
                    roomId,
                    server,
                    EmptyEnv,
                    remoteTool,
                    argsJson,
                    ct,
                    plainEnv: null,
                    workspaceKeyOverride: workspaceKey);

                var cleaned = StripPlaywrightOutput(result.Content);
                if (result.IsError && hasFallback && McpVaultFillBridge.IsToolNotFoundError(result.Content))
                    continue;

                if (result.IsError)
                    return (false, cleaned, "Browser script execution failed.");

                if (TryCheckOutcomeFalse(cleaned, out var errMsg))
                    return (false, cleaned, errMsg ?? "Browser script reported failure.");

                return (true, cleaned, null);
            }
            catch (McpClientException ex)
            {
                if (hasFallback && McpVaultFillBridge.IsToolNotFoundError(ex.Message))
                    continue;

                return (false, "", "Browser session is unavailable.");
            }
        }

        return (false, "", "Browser script execution did not run.");
    }

    private static bool TryCheckOutcomeFalse(string cleaned, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(cleaned)) return false;
        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
            {
                if (doc.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                    error = errEl.GetString();
                return true;
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private static (bool Already, int Cookies, int Origins) ParseHydrationResponse(string cleaned)
    {
        if (string.IsNullOrWhiteSpace(cleaned)) return (false, 0, 0);
        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, 0, 0);
            var already = root.TryGetProperty("already", out var aEl) && aEl.ValueKind == JsonValueKind.True;
            var cookies = root.TryGetProperty("cookies", out var cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt32(out var c) ? c : 0;
            var origins = root.TryGetProperty("origins", out var oEl) && oEl.ValueKind == JsonValueKind.Number && oEl.TryGetInt32(out var o) ? o : 0;
            return (already, cookies, origins);
        }
        catch (JsonException)
        {
            return (false, 0, 0);
        }
    }
}
