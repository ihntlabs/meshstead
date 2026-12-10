using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Meshstead.Mcp;

public enum McpElicitationAction { Accept, Decline, Cancel }

public enum McpElicitationStatus { Pending, Accepted, Declined, Cancelled, TimedOut }

public sealed record McpElicitationField(
    string Name,
    string Type,
    string? Title,
    string? Description,
    bool Required,
    int? MinLength,
    int? MaxLength,
    string? Format,
    IReadOnlyList<string>? EnumValues,
    IReadOnlyList<string>? EnumNames,
    double? Minimum,
    double? Maximum,
    JsonElement? DefaultValue);

public sealed record McpElicitationSchema(
    IReadOnlyList<McpElicitationField> Fields,
    IReadOnlyList<string> Required);

public sealed record McpElicitationRequestInfo(
    Guid Id,
    Guid OrgId,
    Guid RoomId,
    Guid ThreadId,
    Guid TurnId,
    string CallId,
    Guid TargetPersonId,
    IReadOnlyList<Guid> Audience,
    string Agent,
    string ServerSlug,
    string ServerName,
    string ToolName,
    string Message,
    McpElicitationSchema Schema,
    McpElicitationStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ResolvedAt = null);

public sealed record McpElicitationResolution(
    McpElicitationAction Action,
    IReadOnlyDictionary<string, JsonElement>? Content = null);

/// <summary>
/// Strict MCP 2025-06-18 flat primitive object schema parser and response validator.
/// Rejects nested structures, oversized schemas, credential-like field names, and identifiers/enum values
/// that contain invisible or control characters.
/// </summary>
public static class McpElicitationSchemaValidator
{
    public const int MaxSchemaBytes = 65_536;
    public const int MaxFields = 20;
    public const int MaxStringBytes = 4_096;
    public const int MaxMessageLength = 1_000;

    private static readonly HashSet<string> AllowedTypes = new(StringComparer.Ordinal)
    {
        "string", "number", "integer", "boolean",
    };

    private static readonly HashSet<string> AllowedFormats = new(StringComparer.Ordinal)
    {
        "email", "uri", "date", "date-time",
    };

    private static readonly string[] ForbiddenSchemaKeywords = ["$ref", "oneOf", "anyOf", "allOf", "not"];

    public static bool TryParseRequest(
        JsonElement paramsEl,
        out string message,
        out McpElicitationSchema? schema,
        out string? error)
    {
        message = "";
        schema = null;
        error = null;

        if (paramsEl.ValueKind != JsonValueKind.Object)
        {
            error = "Elicitation params must be a JSON object.";
            return false;
        }

        if (!paramsEl.TryGetProperty("message", out var msgEl) || msgEl.ValueKind != JsonValueKind.String)
        {
            error = "Elicitation params must include a string 'message'.";
            return false;
        }

        var cleanMsg = McpTextSanitizer.Sanitize(msgEl.GetString());
        if (string.IsNullOrWhiteSpace(cleanMsg))
        {
            error = "Elicitation message cannot be empty.";
            return false;
        }
        message = cleanMsg.Length <= MaxMessageLength ? cleanMsg : cleanMsg[..MaxMessageLength];

        if (!paramsEl.TryGetProperty("requestedSchema", out var schemaEl) || schemaEl.ValueKind != JsonValueKind.Object)
        {
            error = "Elicitation params must include an object 'requestedSchema'.";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(schemaEl.GetRawText()) > MaxSchemaBytes)
        {
            error = $"Elicitation requestedSchema exceeds {MaxSchemaBytes} bytes.";
            return false;
        }

        foreach (var kw in ForbiddenSchemaKeywords)
        {
            if (schemaEl.TryGetProperty(kw, out _))
            {
                error = $"Elicitation schema cannot use '{kw}'.";
                return false;
            }
        }

        if (!schemaEl.TryGetProperty("type", out var rootTypeEl)
            || rootTypeEl.ValueKind != JsonValueKind.String
            || !string.Equals(rootTypeEl.GetString(), "object", StringComparison.Ordinal))
        {
            error = "Elicitation requestedSchema must have type 'object'.";
            return false;
        }

        if (!schemaEl.TryGetProperty("properties", out var propsEl) || propsEl.ValueKind != JsonValueKind.Object)
        {
            error = "Elicitation requestedSchema must have a 'properties' object.";
            return false;
        }

        var requiredSet = new HashSet<string>(StringComparer.Ordinal);
        var requiredList = new List<string>();
        if (schemaEl.TryGetProperty("required", out var reqEl))
        {
            if (reqEl.ValueKind != JsonValueKind.Array)
            {
                error = "Elicitation 'required' must be an array of field names.";
                return false;
            }
            foreach (var item in reqEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } reqName)
                {
                    error = "Elicitation 'required' entries must be non-empty strings.";
                    return false;
                }
                if (requiredSet.Add(reqName))
                    requiredList.Add(reqName);
            }
        }

        var fields = new List<McpElicitationField>();
        var definedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var prop in propsEl.EnumerateObject())
        {
            if (fields.Count >= MaxFields)
            {
                error = $"Elicitation schema cannot exceed {MaxFields} fields.";
                return false;
            }

            var propName = prop.Name;
            if (string.IsNullOrWhiteSpace(propName) || !string.Equals(McpTextSanitizer.Sanitize(propName), propName, StringComparison.Ordinal))
            {
                error = "Elicitation field names cannot be blank or contain control/invisible characters.";
                return false;
            }
            if (LooksLikeSecretFieldName(propName))
            {
                error = "Elicitation cannot request credential-like fields; use Vault instead.";
                return false;
            }
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                error = $"Field '{propName}' schema must be an object.";
                return false;
            }

            foreach (var kw in ForbiddenSchemaKeywords)
            {
                if (prop.Value.TryGetProperty(kw, out _))
                {
                    error = $"Field '{propName}' cannot use '{kw}'.";
                    return false;
                }
            }

            if (!prop.Value.TryGetProperty("type", out var typeEl)
                || typeEl.ValueKind != JsonValueKind.String
                || typeEl.GetString() is not { } fieldType
                || !AllowedTypes.Contains(fieldType))
            {
                error = $"Field '{propName}' must use a primitive type (string, number, integer, or boolean).";
                return false;
            }

            var title = prop.Value.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                ? NullIfWhiteSpace(McpTextSanitizer.Sanitize(titleEl.GetString()))
                : null;
            var description = prop.Value.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                ? NullIfWhiteSpace(McpTextSanitizer.Sanitize(descEl.GetString()))
                : null;

            int? minLength = null;
            int? maxLength = null;
            string? format = null;
            List<string>? enumValues = null;
            List<string>? enumNames = null;
            double? minimum = null;
            double? maximum = null;

            if (fieldType == "string")
            {
                if (prop.Value.TryGetProperty("minLength", out var minLenEl))
                {
                    if (!TryGetNonNegativeInt(minLenEl, out var ml))
                    {
                        error = $"Field '{propName}' has an invalid minLength.";
                        return false;
                    }
                    minLength = ml;
                }
                if (prop.Value.TryGetProperty("maxLength", out var maxLenEl))
                {
                    if (!TryGetNonNegativeInt(maxLenEl, out var ml))
                    {
                        error = $"Field '{propName}' has an invalid maxLength.";
                        return false;
                    }
                    maxLength = ml;
                }
                if (minLength is { } minL && maxLength is { } maxL && minL > maxL)
                {
                    error = $"Field '{propName}' has minLength > maxLength.";
                    return false;
                }
                if (prop.Value.TryGetProperty("format", out var fmtEl))
                {
                    if (fmtEl.ValueKind != JsonValueKind.String || fmtEl.GetString() is not { } fmt || !AllowedFormats.Contains(fmt))
                    {
                        error = $"Field '{propName}' has an unsupported format.";
                        return false;
                    }
                    format = fmt;
                }
                if (prop.Value.TryGetProperty("enum", out var enumEl))
                {
                    if (enumEl.ValueKind != JsonValueKind.Array || enumEl.GetArrayLength() == 0)
                    {
                        error = $"Field '{propName}' enum must be a non-empty array of strings.";
                        return false;
                    }
                    enumValues = [];
                    foreach (var item in enumEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } val)
                        {
                            error = $"Field '{propName}' enum entries must be strings.";
                            return false;
                        }
                        if (!string.Equals(McpTextSanitizer.Sanitize(val), val, StringComparison.Ordinal))
                        {
                            error = $"Field '{propName}' enum entries cannot contain control/invisible characters.";
                            return false;
                        }
                        enumValues.Add(val);
                    }
                    if (prop.Value.TryGetProperty("enumNames", out var enumNamesEl))
                    {
                        if (enumNamesEl.ValueKind != JsonValueKind.Array || enumNamesEl.GetArrayLength() != enumValues.Count)
                        {
                            error = $"Field '{propName}' enumNames must match enum length.";
                            return false;
                        }
                        enumNames = [];
                        foreach (var item in enumNamesEl.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.String)
                            {
                                error = $"Field '{propName}' enumNames entries must be strings.";
                                return false;
                            }
                            enumNames.Add(McpTextSanitizer.Sanitize(item.GetString()));
                        }
                    }
                }
            }
            else if (fieldType is "number" or "integer")
            {
                if (prop.Value.TryGetProperty("minimum", out var minEl))
                {
                    if (!TryGetFiniteDouble(minEl, out var mn))
                    {
                        error = $"Field '{propName}' has an invalid minimum.";
                        return false;
                    }
                    minimum = mn;
                }
                if (prop.Value.TryGetProperty("maximum", out var maxEl))
                {
                    if (!TryGetFiniteDouble(maxEl, out var mx))
                    {
                        error = $"Field '{propName}' has an invalid maximum.";
                        return false;
                    }
                    maximum = mx;
                }
                if (minimum is { } mnVal && maximum is { } mxVal && mnVal > mxVal)
                {
                    error = $"Field '{propName}' has minimum > maximum.";
                    return false;
                }
            }

            JsonElement? defaultValue = null;
            if (prop.Value.TryGetProperty("default", out var defEl) && defEl.ValueKind != JsonValueKind.Null)
            {
                if (!ValidateFieldValue(fieldType, minLength, maxLength, format, enumValues, minimum, maximum, propName, defEl, out var defErr))
                {
                    error = $"Field '{propName}' has an invalid default: {defErr}";
                    return false;
                }
                defaultValue = defEl.Clone();
            }

            definedNames.Add(propName);
            fields.Add(new McpElicitationField(
                propName,
                fieldType,
                title,
                description,
                requiredSet.Contains(propName),
                minLength,
                maxLength,
                format,
                enumValues,
                enumNames,
                minimum,
                maximum,
                defaultValue));
        }

        if (fields.Count == 0)
        {
            error = "Elicitation requestedSchema must define at least one property.";
            return false;
        }

        foreach (var req in requiredList)
        {
            if (!definedNames.Contains(req))
            {
                error = $"Elicitation required field '{req}' is not defined in properties.";
                return false;
            }
        }

        schema = new McpElicitationSchema(fields, requiredList);
        return true;
    }

    public static bool ValidateContent(
        McpElicitationSchema schema,
        IReadOnlyDictionary<string, JsonElement>? content,
        out Dictionary<string, JsonElement> normalized,
        out string? error)
    {
        normalized = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        error = null;

        if (content is null)
        {
            if (schema.Required.Count > 0)
            {
                error = $"Missing required field '{schema.Required[0]}'.";
                return false;
            }
            return true;
        }

        var byName = schema.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        foreach (var key in content.Keys)
        {
            if (!byName.ContainsKey(key))
            {
                error = $"Unknown field '{key}'.";
                return false;
            }
        }

        foreach (var field in schema.Fields)
        {
            if (!content.TryGetValue(field.Name, out var val) || val.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                if (field.Required)
                {
                    error = $"Field '{field.Title ?? field.Name}' is required.";
                    return false;
                }
                continue;
            }

            if (!ValidateFieldValue(field.Type, field.MinLength, field.MaxLength, field.Format, field.EnumValues, field.Minimum, field.Maximum, field.Title ?? field.Name, val, out error))
                return false;

            normalized[field.Name] = val.Clone();
        }

        return true;
    }

    private static bool ValidateFieldValue(
        string type,
        int? minLength,
        int? maxLength,
        string? format,
        IReadOnlyList<string>? enumValues,
        double? minimum,
        double? maximum,
        string displayName,
        JsonElement val,
        out string? error)
    {
        error = null;
        switch (type)
        {
            case "string":
                if (val.ValueKind != JsonValueKind.String || val.GetString() is not { } s)
                {
                    error = $"Field '{displayName}' must be a string.";
                    return false;
                }
                if (Encoding.UTF8.GetByteCount(s) > MaxStringBytes)
                {
                    error = $"Field '{displayName}' must be at most {MaxStringBytes} bytes.";
                    return false;
                }
                if (minLength is { } minL && s.Length < minL)
                {
                    error = $"Field '{displayName}' must be at least {minL} characters.";
                    return false;
                }
                if (maxLength is { } maxL && s.Length > maxL)
                {
                    error = $"Field '{displayName}' must be at most {maxL} characters.";
                    return false;
                }
                if (enumValues is not null && !enumValues.Contains(s, StringComparer.Ordinal))
                {
                    error = $"Field '{displayName}' must be one of the allowed options.";
                    return false;
                }
                if (format is not null && !ValidateFormat(format, s))
                {
                    error = $"Field '{displayName}' must be a valid {format}.";
                    return false;
                }
                return true;

            case "number":
                if (!TryGetFiniteDouble(val, out var d))
                {
                    error = $"Field '{displayName}' must be a number.";
                    return false;
                }
                if (minimum is { } mn && d < mn)
                {
                    error = $"Field '{displayName}' must be at least {mn}.";
                    return false;
                }
                if (maximum is { } mx && d > mx)
                {
                    error = $"Field '{displayName}' must be at most {mx}.";
                    return false;
                }
                return true;

            case "integer":
                if (!TryGetFiniteDouble(val, out var id) || Math.Truncate(id) != id)
                {
                    error = $"Field '{displayName}' must be an integer.";
                    return false;
                }
                if (minimum is { } imn && id < imn)
                {
                    error = $"Field '{displayName}' must be at least {imn}.";
                    return false;
                }
                if (maximum is { } imx && id > imx)
                {
                    error = $"Field '{displayName}' must be at most {imx}.";
                    return false;
                }
                return true;

            case "boolean":
                if (val.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = $"Field '{displayName}' must be a boolean.";
                    return false;
                }
                return true;

            default:
                error = $"Field '{displayName}' has unsupported type.";
                return false;
        }
    }

    private static bool ValidateFormat(string format, string value) => format switch
    {
        "email" => IsValidEmail(value),
        "uri" => Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Scheme),
        "date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "date-time" => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
        _ => false,
    };

    private static bool IsValidEmail(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsWhiteSpace)) return false;
        var at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@') || at >= value.Length - 1) return false;
        var domain = value[(at + 1)..];
        var dot = domain.IndexOf('.');
        return dot > 0 && dot < domain.Length - 1;
    }

    private static bool LooksLikeSecretFieldName(string name)
    {
        if (McpRules.LooksLikeSecretEnvKey(name)) return true;
        // Also split camelCase / PascalCase / hyphenated identifiers (e.g. apiKey, access-token).
        var tokens = new List<string>();
        var sb = new StringBuilder();
        foreach (var ch in name)
        {
            if (ch is '_' or '-' or '.')
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
            }
            else if (char.IsUpper(ch) && sb.Length > 0 && char.IsLower(sb[^1]))
            {
                tokens.Add(sb.ToString());
                sb.Clear();
                sb.Append(ch);
            }
            else
            {
                sb.Append(ch);
            }
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens.Any(McpRules.LooksLikeSecretEnvKey);
    }

    private static bool TryGetNonNegativeInt(JsonElement el, out int value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value) && value >= 0;
    }

    private static bool TryGetFiniteDouble(JsonElement el, out double value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value) && double.IsFinite(value);
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
