using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Meshstead.BrowserProfiles;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.Mcp;

namespace Meshstead.Tools.BrowserProfiles;

public sealed record BrowserRecordingState(
    bool Active,
    int StepCount,
    int MaskedFieldCount,
    long? StartedAtMs);

public sealed record BrowserRecordingDrainResult(
    bool Succeeded,
    IReadOnlyList<RecordedBrowserStep> Steps,
    int MaskedFieldCount,
    string? Error);

/// <summary>
/// Captures multi-page browser workflows inside Playwright's Node <c>BrowserContext</c> via <c>exposeBinding</c>
/// + <c>addInitScript</c>. Sensitive fields (passwords, hidden inputs, OTP/card autocomplete, and token/secret/2FA
/// names) are masked strictly inside the DOM before any event leaves the browser.
/// </summary>
public sealed partial class BrowserWorkflowRecorder(
    IMcpStdioClient stdioClient,
    ISandboxClient sandboxClient,
    BrowserProfileSessionManager sessions)
{
    private const int MaxSteps = BrowserProfileLimits.MaxRecordedSteps;
    private const int MaxValueChars = BrowserProfileLimits.MaxRecordedValueChars;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [GeneratedRegex("password|one-time-code|cc-|csc|cvv|card", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveAutocompleteRegex();

    [GeneratedRegex("password|passwd|passcode|secret|api[_-]?key|token|otp|totp|2fa|cvv|cvc|ssn", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveFieldNameRegex();

    /// <summary>
    /// Mirrors the in-page masking rule so unit tests and any server-side defense-in-depth checks share one contract.
    /// </summary>
    internal static bool IsSensitiveFieldSignature(
        string? type,
        string? autocomplete,
        string? name,
        string? id,
        string? ariaLabel)
    {
        if (!string.IsNullOrEmpty(type))
        {
            var t = type.Trim();
            if (string.Equals(t, "password", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "hidden", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(autocomplete) && SensitiveAutocompleteRegex().IsMatch(autocomplete))
            return true;

        return (!string.IsNullOrEmpty(name) && SensitiveFieldNameRegex().IsMatch(name))
            || (!string.IsNullOrEmpty(id) && SensitiveFieldNameRegex().IsMatch(id))
            || (!string.IsNullOrEmpty(ariaLabel) && SensitiveFieldNameRegex().IsMatch(ariaLabel));
    }

    public async Task<(bool Ok, BrowserRecordingState? State, string? Error)> StartRecordingAsync(
        BrowserProfileScope personalScope,
        RoomId roomId,
        string workspaceKey,
        CancellationToken ct)
    {
        if (personalScope.ScopeKind != BrowserProfileScopeKind.Personal)
            return (false, null, "Workflow recording is only available in private 1:1 chats.");

        try
        {
            var run = await sandboxClient.RunAsync(
                workspaceKey,
                new RunRequest("/usr/local/bin/meshstead-screen ensure", null, 15, CommandSeconds: 15),
                ct);
            if (run.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(run.Stderr) ? $"exit {run.ExitCode}" : run.Stderr.Trim();
                return (false, null, $"Could not start the live desktop screen ({detail}).");
            }
        }
        catch (SandboxUnavailableException ex)
        {
            return (false, null, ex.Message);
        }

        // Best-effort hydrate existing personal profile before recording begins.
        await sessions.EnsureHydratedAsync(personalScope, roomId, workspaceKey, ct);

        var server = BrowserTool.ServerFor(new OrgId(personalScope.OrgId), personalScope);
        var (ok, cleaned, error) = await BrowserProfileSessionManager.InvokeRunCodeAsync(
            stdioClient,
            new OrgId(personalScope.OrgId),
            roomId,
            server,
            BuildStartRecordingArgumentsJson(),
            workspaceKey,
            ct);

        if (!ok)
            return (false, null, error ?? "Could not start browser workflow recording.");

        return (true, ParseRecordingState(cleaned, defaultActive: true), null);
    }

    public async Task<BrowserRecordingDrainResult> StopAndDrainAsync(
        BrowserProfileScope personalScope,
        RoomId roomId,
        string workspaceKey,
        CancellationToken ct)
    {
        if (personalScope.ScopeKind != BrowserProfileScopeKind.Personal)
            return new BrowserRecordingDrainResult(false, [], 0, "Workflow recording is only available in private 1:1 chats.");

        var server = BrowserTool.ServerFor(new OrgId(personalScope.OrgId), personalScope);
        var (ok, cleaned, error) = await BrowserProfileSessionManager.InvokeRunCodeAsync(
            stdioClient,
            new OrgId(personalScope.OrgId),
            roomId,
            server,
            BuildStopRecordingArgumentsJson(),
            workspaceKey,
            ct);

        if (!ok)
            return new BrowserRecordingDrainResult(false, [], 0, error ?? "Could not stop browser workflow recording.");

        return ParseDrainResult(cleaned);
    }

    public async Task<BrowserRecordingState> GetRecordingStateAsync(
        BrowserProfileScope personalScope,
        RoomId roomId,
        string workspaceKey,
        CancellationToken ct)
    {
        if (personalScope.ScopeKind != BrowserProfileScopeKind.Personal)
            return new BrowserRecordingState(false, 0, 0, null);

        var server = BrowserTool.ServerFor(new OrgId(personalScope.OrgId), personalScope);
        var (ok, cleaned, _) = await BrowserProfileSessionManager.InvokeRunCodeAsync(
            stdioClient,
            new OrgId(personalScope.OrgId),
            roomId,
            server,
            BuildGetStateArgumentsJson(),
            workspaceKey,
            ct);

        if (!ok)
            return new BrowserRecordingState(false, 0, 0, null);

        return ParseRecordingState(cleaned, defaultActive: false);
    }

    internal static string BuildStartRecordingArgumentsJson()
    {
        var code = $$"""
            async (page) => {
              const ctx = page.context();
              const maxSteps = {{MaxSteps}};
              const maxValueChars = {{MaxValueChars}};

              ctx.__meshsteadRecording = {
                active: true,
                startedAt: Date.now(),
                steps: [],
                maskedFields: 0,
              };

              const pushStep = (payload) => {
                const rec = ctx.__meshsteadRecording;
                if (!rec || !rec.active || !payload || typeof payload !== 'object') return;
                const kind = String(payload.kind || '');
                const origin = typeof payload.origin === 'string' ? payload.origin : '';
                const selector = typeof payload.selector === 'string' ? payload.selector.slice(0, 200) : null;
                const label = typeof payload.label === 'string' ? payload.label.slice(0, 120) : null;
                const url = typeof payload.url === 'string' ? payload.url.slice(0, 1024) : null;
                const atMs = typeof payload.atMs === 'number' ? payload.atMs : Date.now();

                if (kind === 'fill_secret') {
                  if (rec.steps.length > 0) {
                    const prev = rec.steps[rec.steps.length - 1];
                    if (prev.kind === 'fill_secret' && prev.origin === origin && prev.selector === selector) {
                      prev.atMs = atMs;
                      if (url) prev.url = url;
                      return;
                    }
                  }
                  rec.maskedFields += 1;
                  if (rec.steps.length >= maxSteps) return;
                  rec.steps.push({ kind: 'fill_secret', url, origin, selector, label, value: null, atMs });
                  return;
                }

                if (kind === 'navigate') {
                  if (!url || url === 'about:blank' || url.startsWith('chrome://')) return;
                  if (rec.steps.length > 0) {
                    const prev = rec.steps[rec.steps.length - 1];
                    if (prev.kind === 'navigate' && prev.url === url) return;
                  }
                  if (rec.steps.length >= maxSteps) return;
                  rec.steps.push({ kind: 'navigate', url, origin, selector: null, label: null, value: null, atMs });
                  return;
                }

                const value = typeof payload.value === 'string' ? payload.value.slice(0, maxValueChars) : null;
                if (kind === 'fill') {
                  if (rec.steps.length > 0) {
                    const prev = rec.steps[rec.steps.length - 1];
                    if (prev.kind === 'fill' && prev.origin === origin && prev.selector === selector) {
                      prev.value = value;
                      prev.atMs = atMs;
                      return;
                    }
                  }
                }
                if (rec.steps.length >= maxSteps) return;
                rec.steps.push({ kind, url, origin, selector, label, value, atMs });
              };

              if (!ctx.__meshsteadBindingInstalled) {
                await ctx.exposeBinding('__meshsteadRecordStep', async (_source, payload) => {
                  pushStep(payload);
                });
                ctx.__meshsteadBindingInstalled = true;
              }

              const attachNav = (p) => {
                if (!p || p.__meshsteadNavHooked) return;
                p.__meshsteadNavHooked = true;
                p.on('framenavigated', (frame) => {
                  try {
                    if (frame !== p.mainFrame()) return;
                    const u = frame.url();
                    if (!u || u === 'about:blank' || u.startsWith('chrome://')) return;
                    pushStep({ kind: 'navigate', url: u, atMs: Date.now() });
                  } catch {}
                });
              };

              if (!ctx.__meshsteadPageListenerInstalled) {
                ctx.on('page', attachNav);
                ctx.__meshsteadPageListenerInstalled = true;
              }
              for (const p of ctx.pages()) attachNav(p);

              const currentUrl = page.url();
              if (currentUrl && currentUrl !== 'about:blank' && !currentUrl.startsWith('chrome://')) {
                pushStep({ kind: 'navigate', url: currentUrl, atMs: Date.now() });
              }

              const installDomRecorder = () => {
                if (window.__meshsteadRecorderInstalled) return;
                window.__meshsteadRecorderInstalled = true;

                const acRe = /password|one-time-code|cc-|csc|cvv|card/i;
                const nameRe = /password|passwd|passcode|secret|api[_-]?key|token|otp|totp|2fa|cvv|cvc|ssn/i;

                const isSensitive = (el) => {
                  if (!el) return false;
                  const type = String(el.getAttribute?.('type') || el.type || '').toLowerCase();
                  if (type === 'password' || type === 'hidden') return true;
                  const ac = String(el.getAttribute?.('autocomplete') || '');
                  if (ac && acRe.test(ac)) return true;
                  const nm = String(el.getAttribute?.('name') || '');
                  const id = String(el.id || '');
                  const aria = String(el.getAttribute?.('aria-label') || '');
                  return nameRe.test(nm) || nameRe.test(id) || nameRe.test(aria);
                };

                const cssEsc = (s) => {
                  try { return CSS.escape(s); } catch { return String(s).replace(/["\\]/g, ''); }
                };

                const selectorFor = (el) => {
                  if (!el || !el.tagName) return null;
                  const tag = el.tagName.toLowerCase();
                  if (el.id) return `#${cssEsc(el.id)}`;
                  const name = el.getAttribute?.('name');
                  if (name) return `${tag}[name="${name.replace(/"/g, '\\"')}"]`;
                  const testId = el.getAttribute?.('data-testid');
                  if (testId) return `[data-testid="${testId.replace(/"/g, '\\"')}"]`;
                  const aria = el.getAttribute?.('aria-label');
                  if (aria) return `${tag}[aria-label="${aria.replace(/"/g, '\\"')}"]`;
                  const type = el.getAttribute?.('type');
                  if (type) return `${tag}[type="${type.replace(/"/g, '\\"')}"]`;
                  return tag;
                };

                const labelFor = (el) => {
                  if (!el) return null;
                  const aria = el.getAttribute?.('aria-label');
                  if (aria) return aria.trim().slice(0, 80);
                  if (el.id) {
                    try {
                      const lbl = document.querySelector(`label[for="${cssEsc(el.id)}"]`);
                      if (lbl && lbl.textContent) return lbl.textContent.trim().slice(0, 80);
                    } catch {}
                  }
                  const ph = el.getAttribute?.('placeholder');
                  if (ph) return ph.trim().slice(0, 80);
                  const txt = (el.innerText || el.textContent || '').trim();
                  return txt ? txt.slice(0, 80) : null;
                };

                const emit = (payload) => {
                  try {
                    if (typeof window.__meshsteadRecordStep === 'function') {
                      window.__meshsteadRecordStep(payload);
                    }
                  } catch {}
                };

                const recordInput = (el) => {
                  if (!el || !el.tagName) return;
                  const tag = el.tagName.toLowerCase();
                  const origin = window.location.origin;
                  const url = window.location.href;
                  const selector = selectorFor(el);
                  const label = labelFor(el);
                  if (tag === 'select') {
                    if (isSensitive(el)) {
                      emit({ kind: 'fill_secret', url, origin, selector, label, value: null, atMs: Date.now() });
                      return;
                    }
                    const opt = el.options && el.selectedIndex >= 0 ? el.options[el.selectedIndex] : null;
                    const val = opt ? (opt.value || opt.text || '') : '';
                    emit({ kind: 'select', url, origin, selector, label, value: String(val).slice(0, {{MaxValueChars}}), atMs: Date.now() });
                    return;
                  }
                  if (tag === 'input' || tag === 'textarea') {
                    const type = String(el.getAttribute?.('type') || el.type || '').toLowerCase();
                    if (type === 'submit' || type === 'button' || type === 'checkbox' || type === 'radio') return;
                    if (isSensitive(el)) {
                      // Never read el.value on sensitive fields.
                      emit({ kind: 'fill_secret', url, origin, selector, label, value: null, atMs: Date.now() });
                      return;
                    }
                    emit({ kind: 'fill', url, origin, selector, label, value: String(el.value || '').slice(0, {{MaxValueChars}}), atMs: Date.now() });
                  }
                };

                document.addEventListener('change', (e) => recordInput(e.target), true);
                document.addEventListener('blur', (e) => recordInput(e.target), true);
                document.addEventListener('click', (e) => {
                  const target = e.target?.closest?.('a,button,input[type="submit"],input[type="button"],input[type="checkbox"],input[type="radio"],[role="button"]');
                  if (!target) return;
                  emit({
                    kind: 'click',
                    url: window.location.href,
                    origin: window.location.origin,
                    selector: selectorFor(target),
                    label: labelFor(target),
                    value: null,
                    atMs: Date.now(),
                  });
                }, true);
                document.addEventListener('submit', (e) => {
                  const form = e.target;
                  if (!form) return;
                  emit({
                    kind: 'submit',
                    url: window.location.href,
                    origin: window.location.origin,
                    selector: selectorFor(form),
                    label: labelFor(form),
                    value: null,
                    atMs: Date.now(),
                  });
                }, true);
              };

              await ctx.addInitScript(installDomRecorder);
              for (const p of ctx.pages()) {
                try { await p.evaluate(installDomRecorder); } catch {}
              }

              return {
                ok: true,
                active: true,
                stepCount: ctx.__meshsteadRecording.steps.length,
                maskedFields: ctx.__meshsteadRecording.maskedFields,
                startedAt: ctx.__meshsteadRecording.startedAt,
              };
            }
            """;

        return JsonSerializer.Serialize(new { code }, JsonOptions);
    }

    internal static string BuildStopRecordingArgumentsJson()
    {
        const string code = """
            async (page) => {
              const ctx = page.context();
              const rec = ctx.__meshsteadRecording;
              if (!rec) {
                return { ok: true, active: false, steps: [], maskedFields: 0, startedAt: null };
              }
              rec.active = false;
              const steps = Array.isArray(rec.steps) ? rec.steps.slice() : [];
              const maskedFields = Number(rec.maskedFields || 0);
              const startedAt = typeof rec.startedAt === 'number' ? rec.startedAt : null;
              rec.steps = [];
              rec.maskedFields = 0;
              return { ok: true, active: false, steps, maskedFields, startedAt };
            }
            """;
        return JsonSerializer.Serialize(new { code }, JsonOptions);
    }

    internal static string BuildGetStateArgumentsJson()
    {
        const string code = """
            async (page) => {
              const ctx = page.context();
              const rec = ctx.__meshsteadRecording;
              if (!rec) {
                return { ok: true, active: false, stepCount: 0, maskedFields: 0, startedAt: null };
              }
              return {
                ok: true,
                active: Boolean(rec.active),
                stepCount: Array.isArray(rec.steps) ? rec.steps.length : 0,
                maskedFields: Number(rec.maskedFields || 0),
                startedAt: typeof rec.startedAt === 'number' ? rec.startedAt : null,
              };
            }
            """;
        return JsonSerializer.Serialize(new { code }, JsonOptions);
    }

    internal static BrowserRecordingDrainResult ParseDrainResult(string cleanedText)
    {
        if (string.IsNullOrWhiteSpace(cleanedText))
            return new BrowserRecordingDrainResult(false, [], 0, "Browser returned an empty recording payload.");

        try
        {
            using var doc = JsonDocument.Parse(cleanedText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new BrowserRecordingDrainResult(false, [], 0, "Browser recording payload was not a JSON object.");

            if (!root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True)
            {
                var err = root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                    ? errEl.GetString()
                    : "Failed to drain recorded browser steps.";
                return new BrowserRecordingDrainResult(false, [], 0, err);
            }

            var maskedFields = root.TryGetProperty("maskedFields", out var mEl) && mEl.ValueKind == JsonValueKind.Number && mEl.TryGetInt32(out var mf)
                ? Math.Max(0, mf)
                : 0;

            var steps = new List<RecordedBrowserStep>();
            if (root.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in stepsEl.EnumerateArray())
                {
                    if (steps.Count >= MaxSteps) break;
                    if (item.ValueKind != JsonValueKind.Object) continue;

                    var kindText = item.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String
                        ? kEl.GetString()?.Trim().ToLowerInvariant()
                        : null;
                    if (!TryParseStepKind(kindText, out var kind)) continue;

                    var url = item.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String
                        ? uEl.GetString()
                        : null;
                    var selector = item.TryGetProperty("selector", out var sEl) && sEl.ValueKind == JsonValueKind.String
                        ? sEl.GetString()
                        : null;
                    var label = item.TryGetProperty("label", out var lEl) && lEl.ValueKind == JsonValueKind.String
                        ? lEl.GetString()
                        : null;
                    string? value = null;
                    if (kind != RecordedBrowserStepKind.FillSecret
                        && item.TryGetProperty("value", out var vEl)
                        && vEl.ValueKind == JsonValueKind.String)
                    {
                        var rawVal = vEl.GetString();
                        value = rawVal is { Length: > MaxValueChars } ? rawVal[..MaxValueChars] : rawVal;
                    }

                    var atMs = item.TryGetProperty("atMs", out var aEl) && aEl.ValueKind == JsonValueKind.Number && aEl.TryGetInt64(out var ts) ? ts : 0L;
                    steps.Add(new RecordedBrowserStep(kind, url, selector, label, value, atMs));
                }
            }

            return new BrowserRecordingDrainResult(true, steps, maskedFields, null);
        }
        catch (JsonException)
        {
            return new BrowserRecordingDrainResult(false, [], 0, "Browser recording payload was not valid JSON.");
        }
    }

    internal static BrowserRecordingState ParseRecordingState(string cleanedText, bool defaultActive)
    {
        if (string.IsNullOrWhiteSpace(cleanedText))
            return new BrowserRecordingState(defaultActive, 0, 0, null);

        try
        {
            using var doc = JsonDocument.Parse(cleanedText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new BrowserRecordingState(defaultActive, 0, 0, null);

            var active = root.TryGetProperty("active", out var aEl) && aEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? aEl.GetBoolean()
                : defaultActive;
            var stepCount = root.TryGetProperty("stepCount", out var sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetInt32(out var sc) ? Math.Max(0, sc) : 0;
            var masked = root.TryGetProperty("maskedFields", out var mEl) && mEl.ValueKind == JsonValueKind.Number && mEl.TryGetInt32(out var mf) ? Math.Max(0, mf) : 0;
            long? startedAt = root.TryGetProperty("startedAt", out var stEl) && stEl.ValueKind == JsonValueKind.Number && stEl.TryGetInt64(out var sa) ? sa : null;
            return new BrowserRecordingState(active, stepCount, masked, startedAt);
        }
        catch (JsonException)
        {
            return new BrowserRecordingState(defaultActive, 0, 0, null);
        }
    }

    private static bool TryParseStepKind(string? raw, out RecordedBrowserStepKind kind)
    {
        switch (raw)
        {
            case "navigate":
                kind = RecordedBrowserStepKind.Navigate;
                return true;
            case "click":
                kind = RecordedBrowserStepKind.Click;
                return true;
            case "fill":
                kind = RecordedBrowserStepKind.Fill;
                return true;
            case "fill_secret":
                kind = RecordedBrowserStepKind.FillSecret;
                return true;
            case "select":
                kind = RecordedBrowserStepKind.Select;
                return true;
            case "submit":
                kind = RecordedBrowserStepKind.Submit;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}
