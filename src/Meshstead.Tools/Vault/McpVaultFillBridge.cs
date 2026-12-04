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
    string? ExpectedUrl);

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
    private const string RunCodeTool = "browser_run_code";
    private const string EvaluateTool = "browser_evaluate";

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
        if (server is null || !server.Enabled || server.Transport != McpTransportKind.Stdio)
        {
            return new VaultFillExecutionResult(
                false,
                $"No enabled Playwright stdio MCP server (slug \"{slug}\") is configured for this organization.");
        }

        var remoteTool = SelectRemoteTool(server);
        if (remoteTool is null)
        {
            return new VaultFillExecutionResult(
                false,
                $"MCP server \"{server.Name}\" does not expose {RunCodeTool} or {EvaluateTool} for blind fill.");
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
        var argsJson = BuildArgumentsJson(remoteTool, request);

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
                server.PlainEnv);

            var scrubbed = KeyShapes.Mask(fullScrubber.Scrub(result.Content), out _);
            var (ok, cleanedSummary) = ExtractResultSummary(scrubbed, result.IsError);
            return new VaultFillExecutionResult(ok, cleanedSummary);
        }
        catch (McpClientException ex)
        {
            return new VaultFillExecutionResult(false, KeyShapes.Mask(fullScrubber.Scrub(ex.Message), out _));
        }
    }

    internal static string? SelectRemoteTool(McpServer server)
    {
        if (server.Tools.Count == 0) return RunCodeTool;
        if (server.Tools.Any(t => string.Equals(t.RemoteName, RunCodeTool, StringComparison.Ordinal))) return RunCodeTool;
        if (server.Tools.Any(t => string.Equals(t.RemoteName, EvaluateTool, StringComparison.Ordinal))) return EvaluateTool;
        return null;
    }

    internal static string BuildArgumentsJson(string remoteTool, VaultFillExecutionRequest request)
    {
        var originsJson = JsonSerializer.Serialize(request.AllowedOrigins, JsonOptions);
        var entriesJson = JsonSerializer.Serialize(
            request.Fields.Select(f => new { field = f.FieldName, selector = f.Selector, value = f.Value }),
            JsonOptions);
        var submitJson = JsonSerializer.Serialize(request.SubmitSelector, JsonOptions);

        if (string.Equals(remoteTool, EvaluateTool, StringComparison.Ordinal))
        {
            var fn = $$"""
                () => {
                  const rawUrl = window.location.href;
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
                    const el = document.querySelector(entry.selector);
                    if (!el) return { ok: false, error: `Element not found for field "${entry.field}".` };
                    const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                    const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                    if (setter) setter.call(el, entry.value);
                    else el.value = entry.value;
                    el.dispatchEvent(new Event('input', { bubbles: true }));
                    el.dispatchEvent(new Event('change', { bubbles: true }));
                    filled.push(entry.field);
                  }
                  const submitSel = {{submitJson}};
                  let submitted = false;
                  if (submitSel) {
                    const btn = document.querySelector(submitSel);
                    if (!btn) return { ok: false, error: 'Submit element not found.' };
                    btn.click();
                    submitted = true;
                  }
                  return { ok: true, origin: actualOrigin, filled, submitted };
                }
                """;
            return JsonSerializer.Serialize(new { function = fn }, JsonOptions);
        }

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
