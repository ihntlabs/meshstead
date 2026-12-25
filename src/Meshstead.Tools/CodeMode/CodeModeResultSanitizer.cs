using Meshstead.Secrets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Tools.CodeMode;

/// <summary>
/// Wall 3 output sanitizer for Code Mode responses. Enforces the mandatory pipeline order:
/// <c>WithoutAnsi -&gt; InvisibleUnicode.Sanitize -&gt; AnswerText.Clean(held + leaseToken) -&gt; InvisibleUnicode.Sanitize</c>
/// so zero-width secret-splitting evasion (e.g. <c>s\u200Bk-proj-...</c>) is collapsed before scanning and
/// no Plane-14 tags, bidi overrides, or lease tokens ever reach sandbox stdout. Fails closed to
/// <see cref="SecretForms.Unchecked"/> on any exception.
/// </summary>
public sealed class CodeModeResultSanitizer(
    IEnumerable<IKnownSecrets>? secretSources = null,
    ILogger<CodeModeResultSanitizer>? logger = null)
{
    private readonly IKnownSecrets[] _secretSources = [.. secretSources ?? []];
    private readonly ILogger _log = logger ?? NullLogger<CodeModeResultSanitizer>.Instance;

    /// <summary>
    /// Lists all held secrets from registered <see cref="IKnownSecrets"/> sources (plus <paramref name="leaseToken"/>)
    /// for argument scrubbing. Returns <c>null</c> on any failure so callers fail closed.
    /// </summary>
    public async Task<IReadOnlyList<string>?> ListRawSecretsAsync(string leaseToken, CancellationToken ct)
    {
        try
        {
            var all = new List<string>();
            foreach (var source in _secretSources)
                all.AddRange(await source.ListAsync(ct).ConfigureAwait(false));
            if (!string.IsNullOrEmpty(leaseToken))
                all.Add(leaseToken);
            return all;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Code Mode could not list known secrets ({Error})", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Builds the <see cref="HeldSecrets"/> set combining every registered <see cref="IKnownSecrets"/> source's
    /// content forms plus the active <paramref name="leaseToken"/>. Returns <c>null</c> on any failure.
    /// </summary>
    public async Task<HeldSecrets?> LoadHeldForContentAsync(string leaseToken)
    {
        try
        {
            var listed = new List<string>();
            foreach (var source in _secretSources)
            {
                var raw = await source.ListAsync(CancellationToken.None).ConfigureAwait(false);
                listed.AddRange(source.ForContent(raw));
            }
            if (!string.IsNullOrEmpty(leaseToken))
                listed.Add(leaseToken);
            return HeldSecrets.Of(listed);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Code Mode could not load held secrets for output scrubbing ({Error})", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Sanitizes and truncates <paramref name="raw"/> to <see cref="CodeModeLimits.MaxPerCallResultChars"/>
    /// using surrogate-safe <see cref="TextCuts.End"/>.
    /// </summary>
    public async Task<(string Text, bool Truncated)> SanitizeAsync(string? raw, string leaseToken, HeldSecrets? preloaded = null)
    {
        if (string.IsNullOrEmpty(raw)) return ("", false);

        try
        {
            var held = preloaded ?? await LoadHeldForContentAsync(leaseToken).ConfigureAwait(false);
            if (held is null)
                return (SecretForms.Unchecked, false);

            return CleanWithHeld(raw, held);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Code Mode output sanitization failed ({Error}); failing closed", ex.GetType().Name);
            return (SecretForms.Unchecked, false);
        }
    }

    /// <summary>
    /// Applies the mandatory Wall 3 scrubbing pipeline synchronously against an already-loaded <see cref="HeldSecrets"/>.
    /// </summary>
    public static (string Text, bool Truncated) CleanWithHeld(string? raw, HeldSecrets? held)
    {
        if (string.IsNullOrEmpty(raw)) return ("", false);
        if (held is null) return (SecretForms.Unchecked, false);

        try
        {
            // Pre-window before regex/Rune passes (matching ExecuteToolHandler.CleanAsync) to bound CPU on
            // multi-MB outputs while leaving a margin so secrets straddling the cut boundary are still caught.
            var margin = Math.Max(CodeModeLimits.ScanMarginChars, held.LongestSpelling);
            var windowLimit = CodeModeLimits.MaxPerCallResultChars + margin;
            var preCut = raw.Length > windowLimit;
            var scanned = preCut ? raw[..TextCuts.End(raw, windowLimit)] : raw;

            // Mandatory order:
            // 1. Strip ANSI escape sequences
            // 2. Strip invisible Unicode (collapses zero-width split secrets like s\u200Bk-...)
            // 3. Scrub held secrets + lease token + known API key shapes
            // 4. Strip any residual invisible Unicode after cleaning
            var noAnsi = SecretForms.WithoutAnsi(scanned);
            var preClean = InvisibleUnicode.Sanitize(noAnsi);
            var cleaned = AnswerText.Clean(preClean, held, out _, out _);
            var postClean = InvisibleUnicode.Sanitize(cleaned);

            if (preCut)
            {
                var safeLen = Math.Max(0, postClean.Length - margin);
                if (safeLen > CodeModeLimits.MaxPerCallResultChars)
                    safeLen = CodeModeLimits.MaxPerCallResultChars;
                return (postClean[..TextCuts.End(postClean, safeLen)], true);
            }

            if (postClean.Length <= CodeModeLimits.MaxPerCallResultChars)
                return (postClean, false);

            var cutAt = TextCuts.End(postClean, CodeModeLimits.MaxPerCallResultChars);
            return (postClean[..cutAt], true);
        }
        catch
        {
            return (SecretForms.Unchecked, false);
        }
    }

    /// <summary>
    /// Applies the mandatory Wall 3 scrubbing pipeline and caps the UTF-8 byte length to
    /// <paramref name="maxBytes"/> (appending <paramref name="truncatedMarker"/> when cut).
    /// Fails closed to <see cref="SecretForms.Unchecked"/> on any failure.
    /// </summary>
    public static (string Text, bool Truncated) CleanWithMaxBytes(
        string? raw,
        HeldSecrets? held,
        int maxBytes,
        string truncatedMarker)
    {
        if (string.IsNullOrEmpty(raw)) return ("", false);
        if (held is null) return (SecretForms.Unchecked, false);
        if (maxBytes <= 0) return ("", true);

        try
        {
            var margin = Math.Max(CodeModeLimits.ScanMarginChars, held.LongestSpelling);
            var windowLimit = maxBytes + margin;
            var preCut = raw.Length > windowLimit;
            var scanned = preCut ? raw[..TextCuts.End(raw, windowLimit)] : raw;

            var noAnsi = SecretForms.WithoutAnsi(scanned);
            var preClean = InvisibleUnicode.Sanitize(noAnsi);
            var cleaned = AnswerText.Clean(preClean, held, out _, out _);
            var postClean = InvisibleUnicode.Sanitize(cleaned);

            if (!preCut && System.Text.Encoding.UTF8.GetByteCount(postClean) <= maxBytes)
                return (postClean, false);

            var markerBytes = System.Text.Encoding.UTF8.GetByteCount(truncatedMarker);
            var contentBudget = Math.Max(0, maxBytes - markerBytes);
            var source = preCut && postClean.Length > margin
                ? postClean[..TextCuts.End(postClean, postClean.Length - margin)]
                : postClean;

            var cut = CutUtf8(source, contentBudget);
            return (cut + truncatedMarker, true);
        }
        catch
        {
            return (SecretForms.Unchecked, false);
        }
    }

    private static string CutUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0 || text.Length == 0) return "";
        if (System.Text.Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;

        var used = 0;
        var index = 0;
        while (index < text.Length)
        {
            var rune = System.Text.Rune.GetRuneAt(text, index);
            var runeBytes = rune.Utf8SequenceLength;
            if (used + runeBytes > maxBytes)
                break;
            used += runeBytes;
            index += rune.Utf16SequenceLength;
        }
        return text[..index];
    }
}
