using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Apps;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools.Apps;

/// <summary>Result of reading one workspace asset during multi-file app bundling.</summary>
public sealed record AppWorkspaceReadResult(byte[]? Bytes, string? Error = null)
{
    public static AppWorkspaceReadResult Found(byte[] bytes) => new(bytes);
    public static AppWorkspaceReadResult NotFound() => new(null, null);
    public static AppWorkspaceReadResult Fail(string error) => new(null, error);
}

/// <summary>Result of inlining local workspace assets into a self-contained Meshstead App HTML bundle.</summary>
public sealed record AppWorkspaceInlineResult(
    bool IsValid,
    string? Html,
    int InlinedAssetCount,
    string? Error)
{
    public static AppWorkspaceInlineResult Ok(string html, int assetCount) => new(true, html, assetCount, null);
    public static AppWorkspaceInlineResult Fail(string error) => new(false, null, 0, error);
}

/// <summary>
/// Single-pass HTML asset inliner for multi-file Meshstead Apps published from a sandbox workspace.
/// Inlines relative <c>&lt;link rel="stylesheet"&gt;</c>, <c>&lt;script src="..."&gt;</c>, and raster
/// <c>&lt;img src="..."&gt;</c> references using <see cref="StringBuilder"/> splicing (never
/// <c>Regex.Replace</c> substitution strings, so minified JS <c>$&amp;</c>/<c>$1</c>/<c>$_</c> tokens
/// are preserved verbatim).
/// </summary>
public static partial class AppWorkspaceInliner
{
    public const int MaxAssets = 32;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly HashSet<string> AllowedImageMimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp",
    };

    [GeneratedRegex("</script", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClosingScriptRegex();

    [GeneratedRegex("</style", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClosingStyleRegex();

    private readonly record struct HtmlAttr(string Name, string? RawValue, bool Quoted, char QuoteChar)
    {
        public string DecodedValue => RawValue is null ? "" : WebUtility.HtmlDecode(RawValue);
    }

    public static async Task<AppWorkspaceInlineResult> InlineAsync(
        string entryHtml,
        string entryWorkspacePath,
        Func<string, CancellationToken, Task<AppWorkspaceReadResult>> readFileAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entryHtml);
        ArgumentNullException.ThrowIfNull(readFileAsync);

        if (!SandboxPath.TryNormalize(entryWorkspacePath, out var normalizedEntry, out var entryPathErr) || normalizedEntry == ".")
            return AppWorkspaceInlineResult.Fail(entryPathErr.Length > 0 ? entryPathErr : "Give the path of the HTML file in \"path\".");

        var lastSlash = normalizedEntry.LastIndexOf('/');
        var baseDir = lastSlash >= 0 ? normalizedEntry[..lastSlash] : "";

        var sb = new StringBuilder(Math.Min(entryHtml.Length + 4096, AppBundleLimits.MaxBundleBytes));
        var runningBytes = 0;
        var assetCount = 0;
        var pos = 0;
        var len = entryHtml.Length;

        bool AppendSegment(string text, out string? sizeError)
        {
            var added = Encoding.UTF8.GetByteCount(text);
            if (runningBytes + added > AppBundleLimits.MaxBundleBytes)
            {
                sizeError = $"App HTML bundle exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit after inlining workspace assets.";
                return false;
            }
            sb.Append(text);
            runningBytes += added;
            sizeError = null;
            return true;
        }

        bool AppendSlice(int start, int count, out string? sizeError)
        {
            if (count <= 0)
            {
                sizeError = null;
                return true;
            }
            var added = Encoding.UTF8.GetByteCount(entryHtml.AsSpan(start, count));
            if (runningBytes + added > AppBundleLimits.MaxBundleBytes)
            {
                sizeError = $"App HTML bundle exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit after inlining workspace assets.";
                return false;
            }
            sb.Append(entryHtml, start, count);
            runningBytes += added;
            sizeError = null;
            return true;
        }

        while (pos < len)
        {
            var lt = entryHtml.IndexOf('<', pos);
            if (lt < 0)
            {
                if (!AppendSlice(pos, len - pos, out var err))
                    return AppWorkspaceInlineResult.Fail(err!);
                break;
            }

            if (!AppendSlice(pos, lt - pos, out var preErr))
                return AppWorkspaceInlineResult.Fail(preErr!);

            // HTML comment: copy verbatim without inspecting inside.
            if (entryHtml.AsSpan(lt).StartsWith("<!--", StringComparison.Ordinal))
            {
                var commentEnd = entryHtml.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                var next = commentEnd >= 0 ? commentEnd + 3 : len;
                if (!AppendSlice(lt, next - lt, out var err))
                    return AppWorkspaceInlineResult.Fail(err!);
                pos = next;
                continue;
            }

            if (!TryReadOpeningTag(entryHtml, lt, out var tagEnd, out var tagName, out var attrs, out var selfClosing))
            {
                if (!AppendSlice(lt, 1, out var err))
                    return AppWorkspaceInlineResult.Fail(err!);
                pos = lt + 1;
                continue;
            }

            if (tagName.Equals("link", StringComparison.OrdinalIgnoreCase))
            {
                if (IsStylesheetLink(attrs, out var href))
                {
                    if (IsSkippedScheme(href))
                    {
                        if (!AppendSlice(lt, tagEnd - lt, out var err))
                            return AppWorkspaceInlineResult.Fail(err!);
                        pos = tagEnd;
                        continue;
                    }

                    if (TryRejectDisallowedUrl(href, "stylesheet", out var urlError))
                        return AppWorkspaceInlineResult.Fail(urlError!);

                    if (++assetCount > MaxAssets)
                        return AppWorkspaceInlineResult.Fail($"App exceeds the maximum of {MaxAssets} inlined workspace assets.");

                    if (!TryResolveAssetPath(baseDir, href, out var resolvedPath, out var resolveError))
                        return AppWorkspaceInlineResult.Fail(resolveError!);

                    var asset = await readFileAsync(resolvedPath, ct);
                    if (asset.Error is not null)
                        return AppWorkspaceInlineResult.Fail(asset.Error);
                    if (asset.Bytes is null)
                        return AppWorkspaceInlineResult.Fail($"Referenced stylesheet '{href}' was not found at '{resolvedPath}'.");

                    if (!TryDecodeUtf8Text(asset.Bytes, resolvedPath, out var css, out var decodeError))
                        return AppWorkspaceInlineResult.Fail(decodeError!);

                    var escapedCss = EscapeClosingTag(css, ClosingStyleRegex(), "<\\/style");
                    var inlinedStyle = "<style>" + escapedCss + "</style>";
                    if (!AppendSegment(inlinedStyle, out var err2))
                        return AppWorkspaceInlineResult.Fail(err2!);

                    pos = tagEnd;
                    continue;
                }

                if (!AppendSlice(lt, tagEnd - lt, out var copyErr))
                    return AppWorkspaceInlineResult.Fail(copyErr!);
                pos = tagEnd;
                continue;
            }

            if (tagName.Equals("style", StringComparison.OrdinalIgnoreCase))
            {
                var next = selfClosing ? tagEnd : FindEndOfRawTextElement(entryHtml, tagEnd, "style");
                if (!AppendSlice(lt, next - lt, out var err))
                    return AppWorkspaceInlineResult.Fail(err!);
                pos = next;
                continue;
            }

            if (tagName.Equals("script", StringComparison.OrdinalIgnoreCase))
            {
                var srcIndex = FindAttrIndex(attrs, "src");
                var hasSrc = srcIndex >= 0 && !string.IsNullOrWhiteSpace(attrs[srcIndex].DecodedValue);
                var next = selfClosing ? tagEnd : FindEndOfRawTextElement(entryHtml, tagEnd, "script");

                if (!hasSrc)
                {
                    if (!AppendSlice(lt, next - lt, out var err))
                        return AppWorkspaceInlineResult.Fail(err!);
                    pos = next;
                    continue;
                }

                var src = attrs[srcIndex].DecodedValue.Trim();
                if (IsSkippedScheme(src))
                {
                    if (!AppendSlice(lt, next - lt, out var err))
                        return AppWorkspaceInlineResult.Fail(err!);
                    pos = next;
                    continue;
                }

                if (TryRejectDisallowedUrl(src, "script", out var urlError))
                    return AppWorkspaceInlineResult.Fail(urlError!);

                if (++assetCount > MaxAssets)
                    return AppWorkspaceInlineResult.Fail($"App exceeds the maximum of {MaxAssets} inlined workspace assets.");

                if (!TryResolveAssetPath(baseDir, src, out var resolvedPath, out var resolveError))
                    return AppWorkspaceInlineResult.Fail(resolveError!);

                var asset = await readFileAsync(resolvedPath, ct);
                if (asset.Error is not null)
                    return AppWorkspaceInlineResult.Fail(asset.Error);
                if (asset.Bytes is null)
                    return AppWorkspaceInlineResult.Fail($"Referenced script '{src}' was not found at '{resolvedPath}'.");

                if (!TryDecodeUtf8Text(asset.Bytes, resolvedPath, out var js, out var decodeError))
                    return AppWorkspaceInlineResult.Fail(decodeError!);

                var escapedJs = EscapeClosingTag(js, ClosingScriptRegex(), "<\\/script");
                var openTag = BuildOpeningTag(tagName, attrs, selfClosing: false, omitAttr: "src");
                var inlinedScript = openTag + escapedJs + "</script>";
                if (!AppendSegment(inlinedScript, out var sizeErr))
                    return AppWorkspaceInlineResult.Fail(sizeErr!);

                pos = next;
                continue;
            }

            if (tagName.Equals("img", StringComparison.OrdinalIgnoreCase))
            {
                var srcIndex = FindAttrIndex(attrs, "src");
                if (srcIndex < 0 || string.IsNullOrWhiteSpace(attrs[srcIndex].DecodedValue))
                {
                    if (!AppendSlice(lt, tagEnd - lt, out var err))
                        return AppWorkspaceInlineResult.Fail(err!);
                    pos = tagEnd;
                    continue;
                }

                var src = attrs[srcIndex].DecodedValue.Trim();
                if (IsSkippedScheme(src))
                {
                    if (!AppendSlice(lt, tagEnd - lt, out var err))
                        return AppWorkspaceInlineResult.Fail(err!);
                    pos = tagEnd;
                    continue;
                }

                if (TryRejectDisallowedUrl(src, "image", out var urlError))
                    return AppWorkspaceInlineResult.Fail(urlError!);

                if (++assetCount > MaxAssets)
                    return AppWorkspaceInlineResult.Fail($"App exceeds the maximum of {MaxAssets} inlined workspace assets.");

                if (!TryResolveAssetPath(baseDir, src, out var resolvedPath, out var resolveError))
                    return AppWorkspaceInlineResult.Fail(resolveError!);

                var asset = await readFileAsync(resolvedPath, ct);
                if (asset.Error is not null)
                    return AppWorkspaceInlineResult.Fail(asset.Error);
                if (asset.Bytes is null)
                    return AppWorkspaceInlineResult.Fail($"Referenced image '{src}' was not found at '{resolvedPath}'.");

                var validation = AppFileValidator.Validate(asset.Bytes, resolvedPath, maxFileBytes: AppBundleLimits.MaxBundleBytes);
                if (!validation.IsValid || validation.ContentType is null || !AllowedImageMimes.Contains(validation.ContentType))
                {
                    var reason = validation.Error ?? $"Unsupported image type '{validation.ContentType}'.";
                    return AppWorkspaceInlineResult.Fail($"Referenced image '{src}' is not a supported raster image (PNG, JPEG, GIF, WebP): {reason}");
                }

                var dataUri = $"data:{validation.ContentType};base64,{Convert.ToBase64String(asset.Bytes)}";
                var rebuiltImg = BuildOpeningTag(tagName, attrs, selfClosing, replaceAttrName: "src", replaceAttrValue: dataUri);
                if (!AppendSegment(rebuiltImg, out var sizeErr))
                    return AppWorkspaceInlineResult.Fail(sizeErr!);

                pos = tagEnd;
                continue;
            }

            if (!AppendSlice(lt, tagEnd - lt, out var defaultErr))
                return AppWorkspaceInlineResult.Fail(defaultErr!);
            pos = tagEnd;
        }

        return AppWorkspaceInlineResult.Ok(sb.ToString(), assetCount);
    }

    private static string EscapeClosingTag(string content, Regex regex, string replacement) =>
        regex.Replace(content, _ => replacement);

    private static bool IsStylesheetLink(List<HtmlAttr> attrs, out string href)
    {
        href = "";
        var relIdx = FindAttrIndex(attrs, "rel");
        var hrefIdx = FindAttrIndex(attrs, "href");
        if (relIdx < 0 || hrefIdx < 0)
            return false;

        var relVal = attrs[relIdx].DecodedValue;
        var isStylesheet = relVal
            .Split([' ', '\t', '\r', '\n', '\f'], StringSplitOptions.RemoveEmptyEntries)
            .Any(token => token.Equals("stylesheet", StringComparison.OrdinalIgnoreCase));

        if (!isStylesheet)
            return false;

        href = attrs[hrefIdx].DecodedValue.Trim();
        return href.Length > 0;
    }

    private static bool IsSkippedScheme(string url) =>
        url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith('#');

    private static bool TryRejectDisallowedUrl(string rawUrl, string kind, out string? error)
    {
        if (rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || rawUrl.StartsWith("//", StringComparison.Ordinal))
        {
            error = $"External {kind} URL '{rawUrl}' is not allowed in Meshstead Apps (connect-src 'none' offline iframe). Bundle local files in the workspace instead.";
            return true;
        }

        // Reject any other explicit URL scheme (e.g. file:, ftp:, javascript:) before any path delimiter.
        var colon = rawUrl.IndexOf(':');
        if (colon >= 0)
        {
            var firstDelim = rawUrl.IndexOfAny(['/', '?', '#']);
            if (firstDelim < 0 || colon < firstDelim)
            {
                error = $"Unsupported {kind} URL scheme in '{rawUrl}'. Use a relative workspace path instead.";
                return true;
            }
        }

        error = null;
        return false;
    }

    internal static bool TryResolveAssetPath(string baseDir, string rawRef, out string normalized, out string? error)
    {
        normalized = null!;
        error = null;

        var stripped = rawRef.Trim();
        var qIdx = stripped.IndexOfAny(['?', '#']);
        if (qIdx >= 0)
            stripped = stripped[..qIdx];

        if (stripped.Length == 0)
        {
            error = $"Asset reference '{rawRef}' is empty.";
            return false;
        }

        string unescaped;
        try
        {
            unescaped = Uri.UnescapeDataString(stripped);
        }
        catch (UriFormatException)
        {
            error = $"Asset path '{rawRef}' contains invalid percent-encoding.";
            return false;
        }

        if (unescaped.StartsWith('/') || unescaped.StartsWith('~'))
        {
            error = $"Asset path '{rawRef}' must be relative to the workspace folder.";
            return false;
        }

        foreach (var ch in unescaped)
        {
            if (ch == '\\' || ch == '\0' || ch < 0x20)
            {
                error = $"Asset path '{rawRef}' contains an invalid character.";
                return false;
            }
        }

        var stack = new List<string>();
        if (!string.IsNullOrEmpty(baseDir))
        {
            foreach (var part in baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
                stack.Add(part);
        }

        foreach (var seg in unescaped.Split('/'))
        {
            if (seg.Length == 0 || seg == ".")
                continue;

            if (seg == "..")
            {
                if (stack.Count == 0)
                {
                    error = $"Asset path '{rawRef}' escapes the workspace root.";
                    return false;
                }
                stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(seg);
        }

        if (stack.Count == 0)
        {
            error = $"Asset path '{rawRef}' does not point to a file.";
            return false;
        }

        var combined = string.Join('/', stack);
        if (!SandboxPath.TryNormalize(combined, out normalized, out var normErr) || normalized == ".")
        {
            error = normErr.Length > 0 ? normErr : $"Asset path '{rawRef}' is invalid.";
            return false;
        }

        return true;
    }

    private static bool TryDecodeUtf8Text(byte[] bytes, string path, out string text, out string? error)
    {
        text = "";
        error = null;

        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            error = $"Referenced asset '{path}' contains NUL bytes and cannot be inlined.";
            return false;
        }

        try
        {
            var span = bytes.AsSpan();
            if (span.StartsWith(Utf8Bom))
                span = span[Utf8Bom.Length..];
            text = StrictUtf8.GetString(span);
            return true;
        }
        catch (DecoderFallbackException)
        {
            error = $"Referenced asset '{path}' is not valid UTF-8.";
            return false;
        }
    }

    private static int FindAttrIndex(List<HtmlAttr> attrs, string name)
    {
        for (var i = 0; i < attrs.Count; i++)
        {
            if (attrs[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string BuildOpeningTag(
        string tagName,
        List<HtmlAttr> attrs,
        bool selfClosing,
        string? omitAttr = null,
        string? replaceAttrName = null,
        string? replaceAttrValue = null)
    {
        var sb = new StringBuilder();
        sb.Append('<').Append(tagName);
        foreach (var attr in attrs)
        {
            if (omitAttr is not null && attr.Name.Equals(omitAttr, StringComparison.OrdinalIgnoreCase))
                continue;

            sb.Append(' ').Append(attr.Name);
            if (replaceAttrName is not null && attr.Name.Equals(replaceAttrName, StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("=\"").Append(replaceAttrValue).Append('"');
                continue;
            }

            if (attr.RawValue is not null)
            {
                if (attr.Quoted)
                    sb.Append('=').Append(attr.QuoteChar).Append(attr.RawValue).Append(attr.QuoteChar);
                else
                    sb.Append('=').Append(attr.RawValue);
            }
        }
        sb.Append(selfClosing ? " />" : ">");
        return sb.ToString();
    }

    private static int FindEndOfRawTextElement(string html, int contentStart, string tagName)
    {
        var pos = contentStart;
        var len = html.Length;
        var prefix = "</" + tagName;

        while (pos < len)
        {
            var idx = html.IndexOf(prefix, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return len;

            var after = idx + prefix.Length;
            if (after < len && IsAsciiLetterOrDigit(html[after]))
            {
                pos = after;
                continue;
            }

            while (after < len && IsHtmlWhitespace(html[after]))
                after++;

            if (after < len && html[after] == '>')
                return after + 1;

            pos = idx + prefix.Length;
        }

        return len;
    }

    private static bool TryReadOpeningTag(
        string html,
        int start,
        out int tagEnd,
        out string tagName,
        out List<HtmlAttr> attrs,
        out bool selfClosing)
    {
        tagEnd = start;
        tagName = "";
        attrs = [];
        selfClosing = false;

        var len = html.Length;
        var i = start + 1;
        if (i >= len || !IsAsciiLetter(html[i]))
            return false;

        var nameStart = i;
        while (i < len && (IsAsciiLetterOrDigit(html[i]) || html[i] is '-' or '_' or ':'))
            i++;
        tagName = html[nameStart..i];

        while (i < len)
        {
            while (i < len && IsHtmlWhitespace(html[i]))
                i++;

            if (i >= len)
                return false;

            if (html[i] == '>')
            {
                tagEnd = i + 1;
                return true;
            }

            if (html[i] == '/' && i + 1 < len && html[i + 1] == '>')
            {
                selfClosing = true;
                tagEnd = i + 2;
                return true;
            }

            var attrNameStart = i;
            while (i < len && !IsHtmlWhitespace(html[i]) && html[i] is not ('=' or '>' or '/'))
                i++;
            if (i == attrNameStart)
            {
                i++;
                continue;
            }

            var attrName = html[attrNameStart..i];
            while (i < len && IsHtmlWhitespace(html[i]))
                i++;

            if (i < len && html[i] == '=')
            {
                i++;
                while (i < len && IsHtmlWhitespace(html[i]))
                    i++;

                if (i < len && html[i] is '"' or '\'')
                {
                    var quote = html[i++];
                    var valStart = i;
                    while (i < len && html[i] != quote)
                        i++;
                    if (i >= len)
                        return false;
                    var rawVal = html[valStart..i];
                    i++; // closing quote
                    attrs.Add(new HtmlAttr(attrName, rawVal, Quoted: true, quote));
                }
                else
                {
                    var valStart = i;
                    while (i < len && !IsHtmlWhitespace(html[i]) && html[i] != '>')
                        i++;
                    var rawVal = html[valStart..i];
                    attrs.Add(new HtmlAttr(attrName, rawVal, Quoted: false, '\0'));
                }
            }
            else
            {
                attrs.Add(new HtmlAttr(attrName, RawValue: null, Quoted: false, '\0'));
            }
        }

        return false;
    }

    private static bool IsHtmlWhitespace(char c) => c is ' ' or '\t' or '\r' or '\n' or '\f';
    private static bool IsAsciiLetter(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');
    private static bool IsAsciiLetterOrDigit(char c) => IsAsciiLetter(c) || c is >= '0' and <= '9';
}
