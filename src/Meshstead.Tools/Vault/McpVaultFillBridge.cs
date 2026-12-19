using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Mcp;
using Meshstead.Secrets;
using Meshstead.Tools.Mcp;
using Meshstead.Vault;

namespace Meshstead.Tools.Vault;

public sealed record VaultFillField(string FieldName, string Selector, string Value, bool IsSecret);

public sealed record VaultFillExecutionRequest(
    OrgId Org,
    RoomId Room,
    string? McpServerSlug,
    IReadOnlyList<string> AllowedOrigins,
    IReadOnlyList<VaultFillField> Fields,
    string? SubmitSelector,
    string? ExpectedUrl,
    string? WorkspaceKey = null,
    McpServer? BuiltInServerOverride = null);

public sealed record VaultFillExecutionResult(bool Succeeded, string Content);

/// <summary>Executes an origin-bound blind fill in the active browser session without returning secret values.</summary>
public interface IVaultBrowserBridge
{
    Task<VaultFillExecutionResult> FillAsync(VaultFillExecutionRequest request, CancellationToken ct);
}

/// <summary>
/// <see cref="IVaultBrowserBridge"/> backed by an org's enabled stdio Playwright MCP server via <see cref="IMcpStdioClient"/>.
/// Checks strict origin match both before calling the MCP server (when <c>ExpectedUrl</c> is supplied) and inside the
/// browser execution script against the live page URL, and scrubs all output/errors with <see cref="McpSecretScrubber"/>.
/// </summary>
public sealed class McpVaultFillBridge(McpServerStore mcpServers, IMcpStdioClient stdioClient) : IVaultBrowserBridge
{
    public const string DefaultServerSlug = "playwright";
    internal const string RunCodeTool = "browser_run_code";
    internal const string RunCodeUnsafeTool = "browser_run_code_unsafe";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<VaultFillExecutionResult> FillAsync(VaultFillExecutionRequest request, CancellationToken ct)
    {
        var rawSecrets = request.Fields
            .Where(f => f.IsSecret && !string.IsNullOrEmpty(f.Value))
            .Select(f => f.Value)
            .ToArray();
        var scrubber = new McpSecretScrubber(null, rawSecrets);

        if (!string.IsNullOrWhiteSpace(request.ExpectedUrl)
            && !VaultOrigin.IsOriginAllowed(request.ExpectedUrl, request.AllowedOrigins))
        {
            return new VaultFillExecutionResult(false, "Origin mismatch: the specified page URL does not match any allowed origin for this vault credential.");
        }

        var slug = string.IsNullOrWhiteSpace(request.McpServerSlug)
            ? DefaultServerSlug
            : request.McpServerSlug.Trim().ToLowerInvariant();

        var server = await mcpServers.FindBySlugAsync(request.Org, slug, ct);
        string? workspaceOverride = null;
        if (server is null || !server.Enabled || server.Transport != McpTransportKind.Stdio)
        {
            if (string.IsNullOrWhiteSpace(request.McpServerSlug) || string.Equals(slug, DefaultServerSlug, StringComparison.Ordinal))
            {
                server = request.BuiltInServerOverride ?? BrowserTool.BuiltInServer(request.Org);
                workspaceOverride = request.WorkspaceKey;
            }
            else
            {
                return new VaultFillExecutionResult(
                    false,
                    $"No enabled Playwright stdio MCP server (slug \"{slug}\") is configured for this organization.");
            }
        }

        var candidates = SelectRemoteToolCandidates(server);
        if (candidates.Count == 0)
        {
            return new VaultFillExecutionResult(
                false,
                $"MCP server \"{server.Name}\" does not expose {RunCodeUnsafeTool} or {RunCodeTool} for blind fill.");
        }

        IReadOnlyDictionary<string, string> env;
        try
        {
            env = await mcpServers.OpenEnvAsync(server, ct);
        }
        catch (InvalidOperationException ex)
        {
            return new VaultFillExecutionResult(false, scrubber.Scrub(ex.Message));
        }

        var fullScrubber = new McpSecretScrubber(env, rawSecrets);
        return await InvokeCandidatesAsync(stdioClient, server, env, fullScrubber, request, workspaceOverride, candidates, ct);
    }

    internal static async Task<VaultFillExecutionResult> InvokeCandidatesAsync(
        IMcpStdioClient stdioClient,
        McpServer server,
        IReadOnlyDictionary<string, string> env,
        McpSecretScrubber fullScrubber,
        VaultFillExecutionRequest request,
        string? workspaceOverride,
        IReadOnlyList<string> candidates,
        CancellationToken ct)
    {
        if (candidates.Count == 0)
        {
            return new VaultFillExecutionResult(
                false,
                $"MCP server \"{server.Name}\" does not expose {RunCodeUnsafeTool} or {RunCodeTool} for blind fill.");
        }

        var argsJson = BuildArgumentsJson(request);
        for (var i = 0; i < candidates.Count; i++)
        {
            var remoteTool = candidates[i];
            var hasFallback = i + 1 < candidates.Count;
            try
            {
                var result = await stdioClient.CallToolAsync(
                    request.Org,
                    request.Room,
                    server,
                    env,
                    remoteTool,
                    argsJson,
                    ct,
                    server.PlainEnv,
                    workspaceOverride);

                var scrubbed = KeyShapes.Mask(fullScrubber.Scrub(result.Content), out _);
                if (result.IsError && hasFallback && IsToolNotFoundError(scrubbed))
                    continue;

                var (ok, cleanedSummary) = ExtractResultSummary(scrubbed, result.IsError);
                return new VaultFillExecutionResult(ok, cleanedSummary);
            }
            catch (McpClientException ex)
            {
                var scrubbedError = KeyShapes.Mask(fullScrubber.Scrub(ex.Message), out _);
                if (hasFallback && IsToolNotFoundError(scrubbedError))
                    continue;

                return new VaultFillExecutionResult(false, scrubbedError);
            }
        }

        return new VaultFillExecutionResult(false, "Blind fill failed without output.");
    }

    internal static IReadOnlyList<string> SelectRemoteToolCandidates(McpServer server)
    {
        if (server.Tools.Count == 0) return [RunCodeUnsafeTool, RunCodeTool];
        if (server.Tools.Any(t => string.Equals(t.RemoteName, RunCodeUnsafeTool, StringComparison.Ordinal)))
            return [RunCodeUnsafeTool, RunCodeTool];
        if (server.Tools.Any(t => string.Equals(t.RemoteName, RunCodeTool, StringComparison.Ordinal)))
            return [RunCodeTool, RunCodeUnsafeTool];
        return [];
    }

    internal static string? SelectRemoteTool(McpServer server)
    {
        var candidates = SelectRemoteToolCandidates(server);
        return candidates.Count > 0 ? candidates[0] : null;
    }

    internal static bool IsToolNotFoundError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        if (message.Contains("unknown tool", StringComparison.OrdinalIgnoreCase)
            || message.Contains("no such tool", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
            && (message.Contains("tool", StringComparison.OrdinalIgnoreCase)
                || message.Contains(RunCodeTool, StringComparison.OrdinalIgnoreCase));
    }

    internal static string BuildArgumentsJson(VaultFillExecutionRequest request)
    {
        var originsJson = JsonSerializer.Serialize(request.AllowedOrigins, JsonOptions);
        var entriesJson = JsonSerializer.Serialize(
            request.Fields.Select(f => new { field = f.FieldName, selector = f.Selector, value = f.Value }),
            JsonOptions);
        var submitJson = JsonSerializer.Serialize(request.SubmitSelector, JsonOptions);

        var code = $$"""
            async (page) => {
              const rawUrl = page.url();
              let parsed;
              try { parsed = new URL(rawUrl); } catch { return { ok: false, error: 'Current page URL is not valid.' }; }
              if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
                return { ok: false, error: 'Blind fill only supports http and https pages.' };
              }
              const port = parsed.port || (parsed.protocol === 'https:' ? '443' : '80');
              const host = parsed.hostname.replace(/^\[|\]$/g, '').toLowerCase();
              const bracketed = host.includes(':') ? `[${host}]` : host;
              const actualOrigin = `${parsed.protocol}//${bracketed}:${port}`;
              const allowed = {{originsJson}};
              if (!allowed.includes(actualOrigin)) {
                return { ok: false, error: `Origin mismatch: active page origin ${actualOrigin} is not in allowed origins.` };
              }
              const entries = {{entriesJson}};
              const filled = [];
              for (const entry of entries) {
                await page.locator(entry.selector).first().fill(entry.value);
                filled.push(entry.field);
              }
              const submitSel = {{submitJson}};
              let submitted = false;
              if (submitSel) {
                await page.locator(submitSel).first().click();
                submitted = true;
              }
              return { ok: true, origin: actualOrigin, filled, submitted };
            }
            """;
        return JsonSerializer.Serialize(new { code }, JsonOptions);
    }

    internal static (bool Ok, string Summary) ExtractResultSummary(string scrubbedContent, bool isError)
    {
        if (string.IsNullOrWhiteSpace(scrubbedContent))
            return (!isError, isError ? "Blind fill failed without output." : "Blind fill completed.");

        // @playwright/mcp often wraps tool output with "### Result\n<json>\n### Ran Playwright code\n```js...```".
        // Strip the echoed code block so neither echoed snippets nor redacted markers reach the LLM transcript.
        var text = scrubbedContent;
        var ranCodeIdx = text.IndexOf("### Ran Playwright code", StringComparison.OrdinalIgnoreCase);
        if (ranCodeIdx >= 0)
            text = text[..ranCodeIdx].Trim();
        if (text.StartsWith("### Result", StringComparison.OrdinalIgnoreCase))
            text = text["### Result".Length..].Trim();

        if (TryParseJsonOutcome(text, out var ok, out var errorMsg))
            return (ok && !isError, ok && !isError ? text : (errorMsg ?? text));

        return (!isError, text);
    }

    private static bool TryParseJsonOutcome(string text, out bool ok, out string? error)
    {
        ok = false;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || okEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            ok = okEl.GetBoolean();
            if (!ok && doc.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                error = errEl.GetString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
