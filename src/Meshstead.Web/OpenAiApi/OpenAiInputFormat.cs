using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace Meshstead.Web.OpenAiApi;

public sealed record OpenAiErrorEnvelope(
    [property: JsonPropertyName("error")] OpenAiErrorBody Error);

public sealed record OpenAiErrorBody(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("code")] string? Code = null);

public static class OpenAiInputFormat
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string ExtractText(JsonElement? content)
    {
        if (content is not { } el)
            return "";

        if (el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? "";

        if (el.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in el.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(part.GetString());
                    continue;
                }

                if (part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("text", out var textProp)
                    && textProp.ValueKind == JsonValueKind.String)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(textProp.GetString());
                }
            }
            return sb.ToString();
        }

        return "";
    }

    public static string? BuildChatPrompt(IReadOnlyList<OpenAiChatMessage>? messages, bool isNewThread)
    {
        if (messages is null || messages.Count == 0)
            return null;

        var lastUserIndex = -1;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (string.Equals(messages[i].Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                lastUserIndex = i;
                break;
            }
        }

        if (lastUserIndex < 0)
            return null;

        var lastUserText = ExtractText(messages[lastUserIndex].Content).Trim();
        if (string.IsNullOrEmpty(lastUserText))
            return null;

        if (!isNewThread || lastUserIndex == 0)
            return lastUserText;

        var sb = new StringBuilder();
        for (var i = 0; i < lastUserIndex; i++)
        {
            var role = messages[i].Role?.Trim().ToLowerInvariant() ?? "user";
            var text = ExtractText(messages[i].Content).Trim();
            if (string.IsNullOrEmpty(text))
                continue;

            if (sb.Length > 0) sb.Append("\n\n");
            if (role is "system" or "developer")
                sb.Append("[Instructions]\n").Append(text);
            else if (role == "assistant")
                sb.Append("Assistant: ").Append(text);
            else
                sb.Append("User: ").Append(text);
        }

        if (sb.Length == 0)
            return lastUserText;

        sb.Append("\n\n").Append(lastUserText);
        return sb.ToString();
    }

    public static string? BuildResponsesPrompt(JsonElement? input, string? instructions, bool isNewThread)
    {
        if (input is not { } el)
            return null;

        string? userText = null;
        if (el.ValueKind == JsonValueKind.String)
        {
            userText = el.GetString()?.Trim();
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            var items = new List<(string Role, string Text)>();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var t = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(t))
                        items.Add(("user", t));
                    continue;
                }

                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var role = item.TryGetProperty("role", out var rProp) && rProp.ValueKind == JsonValueKind.String
                    ? rProp.GetString() ?? "user"
                    : "user";

                var text = item.TryGetProperty("content", out var cProp)
                    ? ExtractText(cProp).Trim()
                    : (item.TryGetProperty("text", out var tProp) && tProp.ValueKind == JsonValueKind.String
                        ? tProp.GetString()?.Trim() ?? ""
                        : "");

                if (!string.IsNullOrEmpty(text))
                    items.Add((role, text));
            }

            if (items.Count > 0)
            {
                var lastUserIdx = items.FindLastIndex(x => string.Equals(x.Role, "user", StringComparison.OrdinalIgnoreCase));
                if (lastUserIdx >= 0)
                {
                    if (!isNewThread || lastUserIdx == 0)
                    {
                        userText = items[lastUserIdx].Text;
                    }
                    else
                    {
                        var sb = new StringBuilder();
                        for (var i = 0; i < lastUserIdx; i++)
                        {
                            if (sb.Length > 0) sb.Append("\n\n");
                            var r = items[i].Role.ToLowerInvariant();
                            if (r is "system" or "developer")
                                sb.Append("[Instructions]\n").Append(items[i].Text);
                            else if (r == "assistant")
                                sb.Append("Assistant: ").Append(items[i].Text);
                            else
                                sb.Append("User: ").Append(items[i].Text);
                        }
                        if (sb.Length > 0)
                            sb.Append("\n\n").Append(items[lastUserIdx].Text);
                        userText = sb.Length > 0 ? sb.ToString() : items[lastUserIdx].Text;
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(userText))
            return null;

        if (isNewThread && !string.IsNullOrWhiteSpace(instructions))
            return $"[Instructions]\n{instructions.Trim()}\n\n{userText}";

        return userText;
    }

    public static IResult Error(int statusCode, string message, string type = "invalid_request_error", string? code = null) =>
        TypedResults.Json(new OpenAiErrorEnvelope(new OpenAiErrorBody(message, type, code)), JsonOptions, statusCode: statusCode);

    public static async Task WriteSseDataAsync<T>(HttpResponse response, T payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await response.WriteAsync($"data: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    public static async Task WriteSseEventAsync<T>(HttpResponse response, string eventName, T payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}
