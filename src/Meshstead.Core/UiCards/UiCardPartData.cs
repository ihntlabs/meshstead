using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Meshstead.Mcp;
using Meshstead.Tools;

namespace Meshstead.UiCards;

/// <summary>
/// Declarative v1 structured UI card payload (<see cref="Meshstead.Rooms.TurnPartKinds.UiCard"/>, version 1).
/// Strictly constrained to 6 block types and 3 action types with a hard 16 KiB serialized JSON cap, Unicode
/// sanitization, strict URL validation, and secret scrubbing.
/// </summary>
public sealed record UiCardPartData(
    string Title,
    string? Subtitle,
    string? Tone,
    string? Badge,
    IReadOnlyList<UiCardBlock> Blocks,
    IReadOnlyList<UiCardAction>? Actions,
    string? Footer,
    bool Untrusted,
    string? CardKey = null)
{
    public const int MaxJsonBytes = 16_384;
    public const int MaxCardKeyChars = 64;
    public const int MaxTitleChars = 120;
    public const int MaxSubtitleChars = 200;
    public const int MaxBadgeChars = 40;
    public const int MaxFooterChars = 200;
    public const int MaxBlocks = 12;
    public const int MaxActions = 4;

    public const int MaxMetricItems = 6;
    public const int MaxKeyValueItems = 12;
    public const int MaxTableColumns = 6;
    public const int MaxTableRows = 25;
    public const int MaxListItems = 15;

    public const int MaxLabelChars = 80;
    public const int MaxMetricValueChars = 80;
    public const int MaxDeltaChars = 60;
    public const int MaxKeyValueChars = 500;
    public const int MaxTableCellChars = 200;
    public const int MaxListTitleChars = 160;
    public const int MaxListDetailChars = 400;
    public const int MaxCalloutChars = 1_000;
    public const int MaxMarkdownChars = 4_000;
    public const int MaxActionLabelChars = 60;
    public const int MaxPromptChars = 2_000;
    public const int MaxCopyTextChars = 4_000;
    public const int MaxUrlChars = 2_048;

    private const int MaxSummaryChars = 500;

    private static readonly HashSet<string> ValidTones = new(StringComparer.Ordinal)
    {
        "neutral", "info", "success", "warning", "danger",
    };

    private static readonly HashSet<string> ValidListStatuses = new(StringComparer.Ordinal)
    {
        "pending", "in_progress", "done", "error",
    };

    private static readonly HashSet<string> ValidActionStyles = new(StringComparer.Ordinal)
    {
        "primary", "secondary", "outline",
    };

    private static readonly Regex InternalSpaSimpleRouteRegex = new(
        @"\A/(?:apps|boards|lists)(?:/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex InternalSpaRoomRouteRegex = new(
        @"\A/rooms/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?:/threads/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowOutOfOrderMetadataProperties = true,
    };

    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    /// <summary>Parses and strictly validates a JSON UI card payload. Returns null on any validation error.</summary>
    public static UiCardPartData? TryParse(string? json) =>
        TryParse(json, out var data, out _) ? data : null;

    /// <summary>
    /// Parses and strictly validates a JSON UI card payload, returning a clear error message on failure.
    /// When <paramref name="forceUntrusted"/> is set, it overrides (or forces) <see cref="Untrusted"/>.
    /// </summary>
    public static bool TryParse(
        string? json,
        [NotNullWhen(true)] out UiCardPartData? data,
        out string? error,
        bool? forceUntrusted = null)
    {
        data = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Card payload is empty.";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(json) > MaxJsonBytes * 2)
        {
            error = $"Card payload exceeds the {MaxJsonBytes} byte limit.";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            error = "Card payload is not valid JSON.";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Card payload must be a JSON object.";
                return false;
            }

            if (!TryReadOptionalString(root, "cardKey", MaxCardKeyChars, out var cardKey, out error))
                return false;

            if (!TryReadRequiredString(root, "title", MaxTitleChars, out var title, out error))
                return false;

            if (!TryReadOptionalString(root, "subtitle", MaxSubtitleChars, out var subtitle, out error))
                return false;

            if (!TryReadOptionalEnum(root, "tone", ValidTones, out var tone, out error))
                return false;

            if (!TryReadOptionalString(root, "badge", MaxBadgeChars, out var badge, out error))
                return false;

            if (!TryReadOptionalString(root, "footer", MaxFooterChars, out var footer, out error))
                return false;

            var untrusted = false;
            if (root.TryGetProperty("untrusted", out var untrustedEl) && untrustedEl.ValueKind != JsonValueKind.Null)
            {
                if (untrustedEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "'untrusted' must be a boolean.";
                    return false;
                }
                untrusted = untrustedEl.GetBoolean();
            }
            if (forceUntrusted.HasValue)
                untrusted = forceUntrusted.Value;

            if (!root.TryGetProperty("blocks", out var blocksEl) || blocksEl.ValueKind != JsonValueKind.Array)
            {
                error = "'blocks' must be a non-empty array.";
                return false;
            }

            var blockCount = blocksEl.GetArrayLength();
            if (blockCount is < 1 or > MaxBlocks)
            {
                error = $"'blocks' must contain between 1 and {MaxBlocks} items.";
                return false;
            }

            var blocks = new List<UiCardBlock>(blockCount);
            var blockIndex = 0;
            foreach (var blockEl in blocksEl.EnumerateArray())
            {
                if (!TryParseBlock(blockEl, blockIndex, out var block, out error))
                    return false;
                blocks.Add(block);
                blockIndex++;
            }

            List<UiCardAction>? actions = null;
            if (root.TryGetProperty("actions", out var actionsEl) && actionsEl.ValueKind != JsonValueKind.Null)
            {
                if (actionsEl.ValueKind != JsonValueKind.Array)
                {
                    error = "'actions' must be an array.";
                    return false;
                }

                var actionCount = actionsEl.GetArrayLength();
                if (actionCount > MaxActions)
                {
                    error = $"'actions' may contain at most {MaxActions} items.";
                    return false;
                }

                if (actionCount > 0)
                {
                    actions = new List<UiCardAction>(actionCount);
                    var actionIndex = 0;
                    foreach (var actionEl in actionsEl.EnumerateArray())
                    {
                        if (!TryParseAction(actionEl, actionIndex, out var action, out error))
                            return false;
                        actions.Add(action);
                        actionIndex++;
                    }
                }
            }

            var candidate = new UiCardPartData(title, subtitle, tone, badge, blocks, actions, footer, untrusted, cardKey);
            if (Encoding.UTF8.GetByteCount(candidate.ToJson()) > MaxJsonBytes)
            {
                error = $"Serialized card exceeds the {MaxJsonBytes} byte limit.";
                return false;
            }

            data = candidate;
            return true;
        }
    }

    /// <summary>Validates and normalizes a constructed <see cref="UiCardPartData"/> instance.</summary>
    public static bool TryValidate(
        UiCardPartData candidate,
        [NotNullWhen(true)] out UiCardPartData? validated,
        out string? error,
        bool? forceUntrusted = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return TryParse(candidate.ToJson(), out validated, out error, forceUntrusted);
    }

    /// <summary>Creates a validated <see cref="UiCardPartData"/> from fields, enforcing all limits and sanitizing text.</summary>
    public static bool TryCreate(
        string title,
        IReadOnlyList<UiCardBlock> blocks,
        [NotNullWhen(true)] out UiCardPartData? data,
        out string? error,
        string? subtitle = null,
        string? tone = null,
        string? badge = null,
        IReadOnlyList<UiCardAction>? actions = null,
        string? footer = null,
        bool untrusted = false,
        string? cardKey = null)
    {
        var candidate = new UiCardPartData(title, subtitle, tone, badge, blocks, actions, footer, untrusted, cardKey);
        return TryValidate(candidate, out data, out error);
    }

    /// <summary>
    /// Returns true when <paramref name="raw"/> is a strict root-relative internal SPA route
    /// (<c>/apps[/uuid]</c>, <c>/boards[/uuid]</c>, <c>/lists[/uuid]</c>, or <c>/rooms/uuid[/threads/uuid]</c>).
    /// Rejects protocol-relative URLs, queries, fragments, backslashes, <c>@</c>, whitespace, and control/format characters.
    /// </summary>
    public static bool IsAllowedInternalSpaPath(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxUrlChars) return false;
        if (raw[0] != '/' || (raw.Length > 1 && raw[1] == '/')) return false;
        if (raw.IndexOfAny(['?', '#', '\\', '@']) >= 0) return false;

        foreach (var rune in raw.EnumerateRunes())
        {
            var v = rune.Value;
            if (v <= 0x20 || v is >= 0x7F and <= 0x9F || v is 0x2028 or 0x2029) return false;
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) return false;
            if (Rune.IsWhiteSpace(rune)) return false;
        }

        return InternalSpaSimpleRouteRegex.IsMatch(raw) || InternalSpaRoomRouteRegex.IsMatch(raw);
    }

    /// <summary>
    /// Validates an <c>open_url</c> action target: allows strict internal SPA routes, <c>https://</c>, or
    /// <c>http://localhost[:port]</c> / <c>http://127.0.0.1[:port]</c>, rejecting embedded credentials,
    /// whitespace, control characters, and Unicode bidi/format characters.
    /// </summary>
    public static bool TryValidateActionUrl(string? raw, [NotNullWhen(true)] out string? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.Length is 0 or > MaxUrlChars) return false;

        foreach (var rune in trimmed.EnumerateRunes())
        {
            var v = rune.Value;
            if (v <= 0x20 || v is >= 0x7F and <= 0x9F || v is 0x2028 or 0x2029) return false;
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) return false;
            if (Rune.IsWhiteSpace(rune)) return false;
        }

        if (IsAllowedInternalSpaPath(trimmed))
        {
            url = trimmed;
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return false;
        if (string.IsNullOrWhiteSpace(parsed.Host)) return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo)) return false;

        // Defense in depth against malformed authority containing '@' before path/query/fragment.
        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return false;
        var afterScheme = trimmed[(schemeEnd + 3)..];
        var authorityEnd = afterScheme.IndexOfAny(['/', '?', '#']);
        var rawAuthority = authorityEnd < 0 ? afterScheme : afterScheme[..authorityEnd];
        if (rawAuthority.Contains('@') || rawAuthority.Contains('\\')) return false;

        if (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            url = trimmed;
            return true;
        }

        if (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parsed.Host, "127.0.0.1", StringComparison.Ordinal)))
        {
            url = trimmed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns a copy of this card with every user-visible and interactive string scrubbed through <paramref name="scrubber"/>
    /// (for secret redaction and key-shape masking before persistence).
    /// </summary>
    public UiCardPartData Scrub(Func<string, string> scrubber)
    {
        ArgumentNullException.ThrowIfNull(scrubber);

        string CleanRequired(string value, int max, string fallback)
        {
            var cleaned = SanitizeAndTrim(scrubber(value));
            if (cleaned.Length == 0) cleaned = fallback;
            return Clamp(cleaned, max);
        }

        string CleanPreservingNewlines(string value, int max, string fallback)
        {
            var cleaned = McpTextSanitizer.Sanitize(scrubber(value)).Trim();
            if (cleaned.Length == 0) cleaned = fallback;
            return Clamp(cleaned, max);
        }

        string? CleanOptional(string? value, int max)
        {
            if (value is null) return null;
            var cleaned = SanitizeAndTrim(scrubber(value));
            return cleaned.Length == 0 ? null : Clamp(cleaned, max);
        }

        var scrubbedBlocks = new List<UiCardBlock>(Blocks.Count);
        foreach (var block in Blocks)
        {
            scrubbedBlocks.Add(block switch
            {
                UiCardMetricsBlock m => new UiCardMetricsBlock(m.Items.Select(i => new UiCardMetricItem(
                    CleanRequired(i.Label, MaxLabelChars, "Metric"),
                    CleanRequired(i.Value, MaxMetricValueChars, "—"),
                    CleanOptional(i.Delta, MaxDeltaChars),
                    i.Tone)).ToList()),

                UiCardKeyValueBlock kv => new UiCardKeyValueBlock(kv.Items.Select(i => new UiCardKeyValueItem(
                    CleanRequired(i.Label, MaxLabelChars, "Field"),
                    Clamp(SanitizeAndTrim(scrubber(i.Value)), MaxKeyValueChars),
                    i.Mono)).ToList()),

                UiCardTableBlock t => new UiCardTableBlock(
                    t.Columns.Select(c => CleanRequired(c, MaxLabelChars, "Column")).ToList(),
                    t.Rows.Select(r => (IReadOnlyList<string>)r.Select(c => Clamp(SanitizeAndTrim(scrubber(c)), MaxTableCellChars)).ToList()).ToList()),

                UiCardListBlock l => new UiCardListBlock(l.Items.Select(i => new UiCardListItem(
                    CleanRequired(i.Title, MaxListTitleChars, "Item"),
                    CleanOptional(i.Detail, MaxListDetailChars),
                    CleanOptional(i.Badge, MaxBadgeChars),
                    i.Tone,
                    i.Status)).ToList()),

                UiCardCalloutBlock c => new UiCardCalloutBlock(
                    CleanPreservingNewlines(c.Text, MaxCalloutChars, "[redacted]"),
                    c.Tone),

                UiCardTextBlock txt => new UiCardTextBlock(
                    CleanPreservingNewlines(txt.Markdown, MaxMarkdownChars, "[redacted]")),

                _ => block,
            });
        }

        List<UiCardAction>? scrubbedActions = null;
        if (Actions is { Count: > 0 })
        {
            scrubbedActions = new List<UiCardAction>(Actions.Count);
            foreach (var action in Actions)
            {
                switch (action)
                {
                    case UiCardSendPromptAction sp:
                        scrubbedActions.Add(new UiCardSendPromptAction(
                            CleanRequired(sp.Label, MaxActionLabelChars, "Send"),
                            CleanPreservingNewlines(sp.Prompt, MaxPromptChars, "[redacted]"),
                            sp.Style));
                        break;

                    case UiCardOpenUrlAction ou:
                        var scrubbedUrl = scrubber(ou.Url);
                        if (TryValidateActionUrl(scrubbedUrl, out var validUrl))
                        {
                            scrubbedActions.Add(new UiCardOpenUrlAction(
                                CleanRequired(ou.Label, MaxActionLabelChars, "Open"),
                                validUrl,
                                ou.Style));
                        }
                        break;

                    case UiCardCopyAction cp:
                        scrubbedActions.Add(new UiCardCopyAction(
                            CleanRequired(cp.Label, MaxActionLabelChars, "Copy"),
                            CleanPreservingNewlines(cp.Text, MaxCopyTextChars, "[redacted]"),
                            cp.Style));
                        break;
                }
            }
            if (scrubbedActions.Count == 0)
                scrubbedActions = null;
        }

        return new UiCardPartData(
            CleanRequired(Title, MaxTitleChars, "Card"),
            CleanOptional(Subtitle, MaxSubtitleChars),
            Tone,
            CleanOptional(Badge, MaxBadgeChars),
            scrubbedBlocks,
            scrubbedActions,
            CleanOptional(Footer, MaxFooterChars),
            Untrusted,
            CleanOptional(CardKey, MaxCardKeyChars));
    }

    /// <summary>Deterministic plain-text summary for LLM recall, history readers, and external chat channels.</summary>
    public string Summary()
    {
        var sb = new StringBuilder();
        sb.Append("Card: ").Append(Title);
        if (!string.IsNullOrWhiteSpace(Badge))
            sb.Append(" [").Append(Badge).Append(']');

        var details = new List<string>();
        foreach (var block in Blocks)
        {
            switch (block)
            {
                case UiCardMetricsBlock m when m.Items.Count > 0:
                    details.Add(string.Join(", ", m.Items.Take(4).Select(i =>
                        string.IsNullOrWhiteSpace(i.Delta) ? $"{i.Label}: {i.Value}" : $"{i.Label}: {i.Value} ({i.Delta})")));
                    break;

                case UiCardKeyValueBlock kv when kv.Items.Count > 0:
                    details.Add(string.Join(", ", kv.Items.Take(4).Select(i => $"{i.Label}: {i.Value}")));
                    break;

                case UiCardTableBlock t:
                    var cols = string.Join(", ", t.Columns.Take(4));
                    details.Add($"Table ({t.Columns.Count} cols × {t.Rows.Count} rows: {cols})");
                    break;

                case UiCardListBlock l when l.Items.Count > 0:
                    var preview = string.Join(", ", l.Items.Take(3).Select(i =>
                        string.IsNullOrWhiteSpace(i.Status) ? i.Title : $"{i.Title} [{i.Status}]"));
                    if (l.Items.Count > 3)
                        preview += $" (+{l.Items.Count - 3} more)";
                    details.Add(preview);
                    break;

                case UiCardCalloutBlock c:
                    details.Add(SingleLine(c.Text, 120));
                    break;

                case UiCardTextBlock txt:
                    details.Add(SingleLine(txt.Markdown, 120));
                    break;
            }

            if (details.Count >= 2) break;
        }

        if (details.Count > 0)
            sb.Append(" — ").Append(string.Join("; ", details));

        var result = sb.ToString();
        return result.Length <= MaxSummaryChars ? result : result[..TextCuts.End(result, MaxSummaryChars)];
    }

    private static bool TryParseBlock(JsonElement el, int index, [NotNullWhen(true)] out UiCardBlock? block, out string? error)
    {
        block = null;
        error = null;
        if (el.ValueKind != JsonValueKind.Object)
        {
            error = $"blocks[{index}] must be an object.";
            return false;
        }

        if (!TryReadRequiredString(el, "type", 32, out var type, out error))
        {
            error = $"blocks[{index}]: {error}";
            return false;
        }

        switch (type)
        {
            case "metrics":
                return TryParseMetricsBlock(el, index, out block, out error);
            case "key_value":
                return TryParseKeyValueBlock(el, index, out block, out error);
            case "table":
                return TryParseTableBlock(el, index, out block, out error);
            case "list":
                return TryParseListBlock(el, index, out block, out error);
            case "callout":
                return TryParseCalloutBlock(el, index, out block, out error);
            case "text":
                return TryParseTextBlock(el, index, out block, out error);
            default:
                error = $"blocks[{index}] has unsupported type '{type}'.";
                return false;
        }
    }

    private static bool TryParseMetricsBlock(JsonElement el, int index, [NotNullWhen(true)] out UiCardBlock? block, out string? error)
    {
        block = null;
        if (!el.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
        {
            error = $"blocks[{index}].items must be an array.";
            return false;
        }
        var count = itemsEl.GetArrayLength();
        if (count is < 1 or > MaxMetricItems)
        {
            error = $"blocks[{index}].items must contain between 1 and {MaxMetricItems} items.";
            return false;
        }

        var items = new List<UiCardMetricItem>(count);
        var i = 0;
        foreach (var itemEl in itemsEl.EnumerateArray())
        {
            if (itemEl.ValueKind != JsonValueKind.Object)
            {
                error = $"blocks[{index}].items[{i}] must be an object.";
                return false;
            }
            if (!TryReadRequiredString(itemEl, "label", MaxLabelChars, out var label, out error)
                || !TryReadRequiredString(itemEl, "value", MaxMetricValueChars, out var value, out error)
                || !TryReadOptionalString(itemEl, "delta", MaxDeltaChars, out var delta, out error)
                || !TryReadOptionalEnum(itemEl, "tone", ValidTones, out var tone, out error))
            {
                error = $"blocks[{index}].items[{i}]: {error}";
                return false;
            }
            items.Add(new UiCardMetricItem(label, value, delta, tone));
            i++;
        }

        block = new UiCardMetricsBlock(items);
        error = null;
        return true;
    }

    private static bool TryParseKeyValueBlock(JsonElement el, int index, [NotNullWhen(true)] out UiCardBlock? block, out string? error)
    {
        block = null;
        if (!el.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
        {
            error = $"blocks[{index}].items must be an array.";
            return false;
        }
        var count = itemsEl.GetArrayLength();
        if (count is < 1 or > MaxKeyValueItems)
        {
            error = $"blocks[{index}].items must contain between 1 and {MaxKeyValueItems} items.";
            return false;
        }

        var items = new List<UiCardKeyValueItem>(count);
        var i = 0;
        foreach (var itemEl in itemsEl.EnumerateArray())
        {
            if (itemEl.ValueKind != JsonValueKind.Object)
            {
                error = $"blocks[{index}].items[{i}] must be an object.";
                return false;
            }
            if (!TryReadRequiredString(itemEl, "label", MaxLabelChars, out var label, out error))
            {
                error = $"blocks[{index}].items[{i}]: {error}";
                return false;
            }
            if (!itemEl.TryGetProperty("value", out var valueEl) || valueEl.ValueKind != JsonValueKind.String)
            {
                error = $"blocks[{index}].items[{i}]: 'value' must be a string.";
                return false;
            }
            var value = SanitizeAndTrim(valueEl.GetString() ?? "");
            if (value.Length > MaxKeyValueChars)
            {
                error = $"blocks[{index}].items[{i}]: 'value' must be at most {MaxKeyValueChars} characters.";
                return false;
            }

            var mono = false;
            if (itemEl.TryGetProperty("mono", out var monoEl) && monoEl.ValueKind != JsonValueKind.Null)
            {
                if (monoEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = $"blocks[{index}].items[{i}]: 'mono' must be a boolean.";
                    return false;
                }
                mono = monoEl.GetBoolean();
            }

            items.Add(new UiCardKeyValueItem(label, value, mono));
            i++;
        }

        block = new UiCardKeyValueBlock(items);
        error = null;
        return true;
    }

    private static bool TryParseTableBlock(JsonElement el, int index, [NotNullWhen(true)] out UiCardBlock? block, out string? error)
    {
        block = null;
        if (!el.TryGetProperty("columns", out var colsEl) || colsEl.ValueKind != JsonValueKind.Array)
        {
            error = $"blocks[{index}].columns must be an array.";
            return false;
        }
        var colCount = colsEl.GetArrayLength();
        if (colCount is < 1 or > MaxTableColumns)
        {
            error = $"blocks[{index}].columns must contain between 1 and {MaxTableColumns} columns.";
            return false;
        }

        var columns = new List<string>(colCount);
        var c = 0;
        foreach (var colEl in colsEl.EnumerateArray())
        {
            if (colEl.ValueKind != JsonValueKind.String)
            {
                error = $"blocks[{index}].columns[{c}] must be a string.";
                return false;
            }
            var col = SanitizeAndTrim(colEl.GetString() ?? "");
            if (col.Length is 0 or > MaxLabelChars)
            {
                error = $"blocks[{index}].columns[{c}] must be 1–{MaxLabelChars} characters.";
                return false;
            }
            columns.Add(col);
            c++;
        }

        if (!el.TryGetProperty("rows", out var rowsEl) || rowsEl.ValueKind != JsonValueKind.Array)
        {
            error = $"blocks[{index}].rows must be an array.";
            return false;
        }
        var rowCount = rowsEl.GetArrayLength();
        if (rowCount is < 1 or > MaxTableRows)
        {
            error = $"blocks[{index}].rows must contain between 1 and {MaxTableRows} rows.";
            return false;
        }

        var rows = new List<IReadOnlyList<string>>(rowCount);
        var r = 0;
        foreach (var rowEl in rowsEl.EnumerateArray())
        {
            if (rowEl.ValueKind != JsonValueKind.Array)
            {
                error = $"blocks[{index}].rows[{r}] must be an array.";
                return false;
            }

            var cells = new List<string>(colCount);
            foreach (var cellEl in rowEl.EnumerateArray())
            {
                if (cells.Count >= colCount) break;
                string rawCell;
                if (cellEl.ValueKind == JsonValueKind.String)
                    rawCell = cellEl.GetString() ?? "";
                else if (cellEl.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    rawCell = cellEl.GetRawText();
                else if (cellEl.ValueKind == JsonValueKind.Null)
                    rawCell = "";
                else
                {
                    error = $"blocks[{index}].rows[{r}] cells must be scalar values.";
                    return false;
                }

                var cell = SanitizeAndTrim(rawCell);
                if (cell.Length > MaxTableCellChars)
                {
                    error = $"blocks[{index}].rows[{r}] cell exceeds {MaxTableCellChars} characters.";
                    return false;
                }
                cells.Add(cell);
            }

            while (cells.Count < colCount)
                cells.Add("");

            rows.Add(cells);
            r++;
        }

        block = new UiCardTableBlock(columns, rows);
        error = null;
        return true;
    }

    private static bool TryParseListBlock(JsonElement el, int index, [NotNullWhen(true)] out UiCardBlock? block, out string? error)
    {
        block = null;
        if (!el.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
        {
            error = $"blocks[{index}].items must be an array.";
            return false;
        }
        var count = itemsEl.GetArrayLength();
        if (count is < 1 or > MaxListItems)
        {
            error = $"blocks[{index}].items must contain between 1 and {MaxListItems} items.";
            return false;
        }

        var items = new List<UiCardListItem>(count);
        var i = 0;
        foreach (var itemEl in itemsEl.EnumerateArray())
        {
            if (itemEl.ValueKind != JsonValueKind.Object)
            {
                error = $"blocks[{index}].items[{i}] must be an object.";
                return false;
            }
            if (!TryReadRequiredString(itemEl, "title", MaxListTitleChars, out var title, out error)
                || !TryReadOptionalString(itemEl, "detail", MaxListDetailChars, out var detail, out error)
                || !TryReadOptionalString(itemEl, "badge", MaxBadgeChars, out var badge, out error)
                || !TryReadOptionalEnum(itemEl, "tone", ValidTones, out var tone, out error)
                || !TryReadOptionalEnum(itemEl, "status", ValidListStatuses, out var status, out error))
            {
                error = $"blocks[{index}].items[{i}]: {error}";
                return false;
            }
            items.Add(new UiCardListItem(title, detail, badge, tone, status));
            i++;
        }

        block = new UiCardListBlock(items);
        error = null;
        return true;
    }

    private static bool TryParseCalloutBlock(JsonElement el, int index, [NotNullWhen(true)] out UiCardBlock? block, out string? error)
    {
        block = null;
        if (!TryReadRequiredMultilineString(el, "text", MaxCalloutChars, out var text, out error)
            || !TryReadOptionalEnum(el, "tone", ValidTones, out var tone, out error))
        {
            error = $"blocks[{index}]: {error}";
            return false;
        }

        block = new UiCardCalloutBlock(text, tone);
        error = null;
        return true;
    }

    private static bool TryParseTextBlock(JsonElement el, int index, [NotNullWhen(true)] out UiCardBlock? block, out string? error)
    {
        block = null;
        if (!TryReadRequiredMultilineString(el, "markdown", MaxMarkdownChars, out var markdown, out error))
        {
            error = $"blocks[{index}]: {error}";
            return false;
        }

        block = new UiCardTextBlock(markdown);
        error = null;
        return true;
    }

    private static bool TryParseAction(JsonElement el, int index, [NotNullWhen(true)] out UiCardAction? action, out string? error)
    {
        action = null;
        error = null;
        if (el.ValueKind != JsonValueKind.Object)
        {
            error = $"actions[{index}] must be an object.";
            return false;
        }

        if (!TryReadRequiredString(el, "type", 32, out var type, out error)
            || !TryReadRequiredString(el, "label", MaxActionLabelChars, out var label, out error)
            || !TryReadOptionalEnum(el, "style", ValidActionStyles, out var style, out error))
        {
            error = $"actions[{index}]: {error}";
            return false;
        }

        switch (type)
        {
            case "send_prompt":
                if (!TryReadRequiredMultilineString(el, "prompt", MaxPromptChars, out var prompt, out error))
                {
                    error = $"actions[{index}]: {error}";
                    return false;
                }
                action = new UiCardSendPromptAction(label, prompt, style);
                return true;

            case "open_url":
                if (!el.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
                {
                    error = $"actions[{index}]: 'url' must be a string.";
                    return false;
                }
                var rawUrl = urlEl.GetString();
                if (!TryValidateActionUrl(rawUrl, out var validUrl))
                {
                    error = $"actions[{index}]: 'url' must be a valid https:// (or http://localhost / http://127.0.0.1) URL without embedded credentials or control characters.";
                    return false;
                }
                action = new UiCardOpenUrlAction(label, validUrl, style);
                return true;

            case "copy":
                if (!TryReadRequiredMultilineString(el, "text", MaxCopyTextChars, out var copyText, out error))
                {
                    error = $"actions[{index}]: {error}";
                    return false;
                }
                action = new UiCardCopyAction(label, copyText, style);
                return true;

            default:
                error = $"actions[{index}] has unsupported type '{type}'.";
                return false;
        }
    }

    private static bool TryReadRequiredString(JsonElement obj, string prop, int maxLen, [NotNullWhen(true)] out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String)
        {
            error = $"'{prop}' is required and must be a string.";
            return false;
        }
        var sanitized = SanitizeAndTrim(el.GetString() ?? "");
        if (sanitized.Length == 0)
        {
            error = $"'{prop}' cannot be empty.";
            return false;
        }
        if (sanitized.Length > maxLen)
        {
            error = $"'{prop}' must be at most {maxLen} characters.";
            return false;
        }
        value = sanitized;
        return true;
    }

    private static bool TryReadRequiredMultilineString(JsonElement obj, string prop, int maxLen, [NotNullWhen(true)] out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String)
        {
            error = $"'{prop}' is required and must be a string.";
            return false;
        }
        var sanitized = McpTextSanitizer.Sanitize(el.GetString() ?? "").Trim();
        if (sanitized.Length == 0)
        {
            error = $"'{prop}' cannot be empty.";
            return false;
        }
        if (sanitized.Length > maxLen)
        {
            error = $"'{prop}' must be at most {maxLen} characters.";
            return false;
        }
        value = sanitized;
        return true;
    }

    private static bool TryReadOptionalString(JsonElement obj, string prop, int maxLen, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"'{prop}' must be a string.";
            return false;
        }
        var sanitized = SanitizeAndTrim(el.GetString() ?? "");
        if (sanitized.Length == 0)
            return true;
        if (sanitized.Length > maxLen)
        {
            error = $"'{prop}' must be at most {maxLen} characters.";
            return false;
        }
        value = sanitized;
        return true;
    }

    private static bool TryReadOptionalEnum(JsonElement obj, string prop, HashSet<string> allowed, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"'{prop}' must be a string.";
            return false;
        }
        var raw = SanitizeAndTrim(el.GetString() ?? "").ToLowerInvariant();
        if (raw.Length == 0) return true;
        if (!allowed.Contains(raw))
        {
            error = $"'{prop}' value '{raw}' is not allowed.";
            return false;
        }
        value = raw;
        return true;
    }

    private static string SanitizeAndTrim(string value)
    {
        var sanitized = McpTextSanitizer.Sanitize(value).Trim();
        return sanitized;
    }

    private static string Clamp(string value, int max) =>
        value.Length <= max ? value : value[..TextCuts.End(value, max)];

    private static string SingleLine(string value, int max)
    {
        var collapsed = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return collapsed.Length <= max ? collapsed : collapsed[..TextCuts.End(collapsed, max - 1)] + "…";
    }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(UiCardMetricsBlock), "metrics")]
[JsonDerivedType(typeof(UiCardKeyValueBlock), "key_value")]
[JsonDerivedType(typeof(UiCardTableBlock), "table")]
[JsonDerivedType(typeof(UiCardListBlock), "list")]
[JsonDerivedType(typeof(UiCardCalloutBlock), "callout")]
[JsonDerivedType(typeof(UiCardTextBlock), "text")]
public abstract record UiCardBlock;

public sealed record UiCardMetricItem(string Label, string Value, string? Delta = null, string? Tone = null);

public sealed record UiCardMetricsBlock(IReadOnlyList<UiCardMetricItem> Items) : UiCardBlock;

public sealed record UiCardKeyValueItem(string Label, string Value, bool Mono = false);

public sealed record UiCardKeyValueBlock(IReadOnlyList<UiCardKeyValueItem> Items) : UiCardBlock;

public sealed record UiCardTableBlock(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows) : UiCardBlock;

public sealed record UiCardListItem(string Title, string? Detail = null, string? Badge = null, string? Tone = null, string? Status = null);

public sealed record UiCardListBlock(IReadOnlyList<UiCardListItem> Items) : UiCardBlock;

public sealed record UiCardCalloutBlock(string Text, string? Tone = null) : UiCardBlock;

public sealed record UiCardTextBlock(string Markdown) : UiCardBlock;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(UiCardSendPromptAction), "send_prompt")]
[JsonDerivedType(typeof(UiCardOpenUrlAction), "open_url")]
[JsonDerivedType(typeof(UiCardCopyAction), "copy")]
public abstract record UiCardAction
{
    public required string Label { get; init; }
    public string? Style { get; init; }
}

public sealed record UiCardSendPromptAction : UiCardAction
{
    public string Prompt { get; init; } = "";

    [SetsRequiredMembers]
    public UiCardSendPromptAction(string label, string prompt, string? style = null)
    {
        Label = label;
        Prompt = prompt;
        Style = style;
    }
}

public sealed record UiCardOpenUrlAction : UiCardAction
{
    public string Url { get; init; } = "";

    [SetsRequiredMembers]
    public UiCardOpenUrlAction(string label, string url, string? style = null)
    {
        Label = label;
        Url = url;
        Style = style;
    }
}

public sealed record UiCardCopyAction : UiCardAction
{
    public string Text { get; init; } = "";

    [SetsRequiredMembers]
    public UiCardCopyAction(string label, string text, string? style = null)
    {
        Label = label;
        Text = text;
        Style = style;
    }
}
