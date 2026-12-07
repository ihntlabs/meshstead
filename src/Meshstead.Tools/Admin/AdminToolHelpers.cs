using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Orgs;

namespace Meshstead.Tools.Admin;

/// <summary>Shared authorization and JSON argument parsing helpers for admin harness tools.</summary>
internal static class AdminToolHelpers
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static async Task<(Person? Admin, string? Failure)> AuthorizeActiveAdminAsync(
        TurnContext ctx,
        IQuerySession q,
        string actionDescription,
        CancellationToken ct)
    {
        if (ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Job))
            return (null, $"Scheduled jobs cannot {actionDescription}.");

        var person = await q.LoadAsync<Person>(ctx.Speaker.Value, ct);
        if (person is null || person.OrgId != ctx.Org.Value || person.Role != OrgRole.Admin || person.DisabledAt is not null)
            return (null, $"Only an active org admin can {actionDescription}.");

        return (person, null);
    }

    internal static bool TryParseObject(string rawJson, out JsonElement root, out string? error)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            using var emptyDoc = JsonDocument.Parse("{}");
            root = emptyDoc.RootElement.Clone();
            error = null;
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                root = default;
                error = "Tool arguments must be a JSON object.";
                return false;
            }
            root = doc.RootElement.Clone();
            error = null;
            return true;
        }
        catch (JsonException)
        {
            root = default;
            error = "Tool arguments were not valid JSON.";
            return false;
        }
    }

    internal static bool TryGetRequiredString(JsonElement root, string name, out string value, out string? error)
    {
        value = "";
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            error = $"Parameter \"{name}\" is required.";
            return false;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"Parameter \"{name}\" must be a string.";
            return false;
        }
        var s = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(s))
        {
            error = $"Parameter \"{name}\" is required.";
            return false;
        }
        value = s;
        return true;
    }

    internal static bool TryGetOptionalString(JsonElement root, string name, out bool provided, out string? value, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            provided = false;
            value = null;
            return true;
        }
        provided = true;
        if (el.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            value = null;
            error = $"Parameter \"{name}\" must be a string or null.";
            return false;
        }
        value = el.GetString();
        return true;
    }

    internal static bool TryGetOptionalBool(JsonElement root, string name, out bool provided, out bool? value, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            provided = false;
            value = null;
            return true;
        }
        provided = true;
        if (el.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            value = null;
            error = $"Parameter \"{name}\" must be a boolean.";
            return false;
        }
        value = el.GetBoolean();
        return true;
    }

    internal static bool TryGetOptionalInt(JsonElement root, string name, out bool provided, out int? value, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            provided = false;
            value = null;
            return true;
        }
        provided = true;
        if (el.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var parsed))
        {
            value = null;
            error = $"Parameter \"{name}\" must be an integer or null.";
            return false;
        }
        value = parsed;
        return true;
    }

    internal static bool TryGetOptionalGuid(JsonElement root, string name, out bool provided, out Guid? value, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            provided = false;
            value = null;
            return true;
        }
        provided = true;
        if (el.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            value = null;
            error = $"Parameter \"{name}\" must be a GUID string or null.";
            return false;
        }
        var raw = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            value = null;
            return true;
        }
        if (!Guid.TryParse(raw, out var parsed))
        {
            value = null;
            error = $"Parameter \"{name}\" must be a valid GUID string.";
            return false;
        }
        value = parsed;
        return true;
    }

    internal static bool TryGetRequiredGuid(JsonElement root, string name, out Guid value, out string? error)
    {
        value = Guid.Empty;
        if (!TryGetRequiredString(root, name, out var raw, out error))
            return false;
        if (!Guid.TryParse(raw, out value))
        {
            error = $"Parameter \"{name}\" must be a valid GUID string.";
            return false;
        }
        return true;
    }

    internal static bool TryGetOptionalGuidList(JsonElement root, string name, out bool provided, out List<Guid> ids, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            provided = false;
            ids = [];
            return true;
        }
        provided = true;
        if (el.ValueKind == JsonValueKind.Null)
        {
            ids = [];
            return true;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            ids = [];
            error = $"Parameter \"{name}\" must be an array of GUID strings.";
            return false;
        }
        ids = [];
        var seen = new HashSet<Guid>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var gid))
            {
                error = $"Every item in \"{name}\" must be a valid GUID string.";
                return false;
            }
            if (seen.Add(gid))
                ids.Add(gid);
        }
        return true;
    }

    internal static bool TryGetOptionalStringList(JsonElement root, string name, out bool provided, out List<string> values, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            provided = false;
            values = [];
            return true;
        }
        provided = true;
        if (el.ValueKind == JsonValueKind.Null)
        {
            values = [];
            return true;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            values = [];
            error = $"Parameter \"{name}\" must be an array of strings.";
            return false;
        }
        values = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                error = $"Every item in \"{name}\" must be a non-empty string.";
                return false;
            }
            var s = item.GetString()!.Trim();
            if (seen.Add(s))
                values.Add(s);
        }
        return true;
    }
}
