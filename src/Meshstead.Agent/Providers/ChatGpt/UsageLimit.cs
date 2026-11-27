using System.Text.Json;

namespace Meshstead.Providers.ChatGpt;

/// <summary>Recognises the ChatGPT subscription's usage limit, from an HTTP 429 body or a failure inside a stream.</summary>
public static class UsageLimit
{
    private static readonly string[] Markers = ["usage_limit_reached", "insufficient_quota", "usage_not_included"];

    /// <summary>
    /// True when <paramref name="errorJson"/> (one error object: <c>{"type"?, "code"?, "resets_at"?}</c>) is a usage
    /// limit. <paramref name="resetsIn"/> is the time left until <c>resets_at</c> (Unix seconds), when it is given and
    /// still ahead.
    /// </summary>
    public static bool TryRead(string errorJson, DateTimeOffset now, out TimeSpan? resetsIn)
    {
        resetsIn = null;
        try
        {
            using var doc = JsonDocument.Parse(errorJson);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object) return false;
            if (!Markers.Contains(Text(e, "type")) && !Markers.Contains(Text(e, "code"))) return false;
            if (e.TryGetProperty("resets_at", out var at) && at.TryGetInt64(out var seconds))
            {
                var left = DateTimeOffset.FromUnixTimeSeconds(seconds) - now;
                if (left > TimeSpan.Zero) resetsIn = left;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The message an admin and the room see.</summary>
    public static string Message(TimeSpan? resetsIn)
    {
        const string head = "The ChatGPT account has reached its usage limit.";
        if (resetsIn is not { } left) return head;
        var when = left.TotalHours >= 1
            ? Plural((int)Math.Round(left.TotalHours), "hour")
            : Plural(Math.Max(1, (int)Math.Round(left.TotalMinutes)), "minute");
        return $"{head} It resets in about {when}.";
    }

    private static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
