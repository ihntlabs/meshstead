using System.ClientModel;
using System.Text.Json;

namespace Porchlight.Providers;

/// <summary>Turns a provider failure into one line an admin can act on.</summary>
public static class ProviderErrors
{
    /// <summary>
    /// For an HTTP error from an OpenAI-compatible provider, the provider's own message
    /// (<c>{"error":{"message":…}}</c>) — the SDK's exception message only repeats the error type.
    /// </summary>
    public static string Describe(Exception e)
    {
        if (e is ClientResultException http && ReadMessage(http) is { Length: > 0 } message)
            return $"HTTP {http.Status}: {message}";
        return e.Message;
    }

    private static string? ReadMessage(ClientResultException e)
    {
        try
        {
            var content = e.GetRawResponse()?.Content;
            if (content is null || content.ToMemory().IsEmpty) return null;
            using var json = JsonDocument.Parse(content);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString();
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    return m.GetString();
            }
            return root.TryGetProperty("message", out var top) && top.ValueKind == JsonValueKind.String ? top.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null; // unbuffered or non-JSON body: fall back to the exception's own message
        }
    }
}
