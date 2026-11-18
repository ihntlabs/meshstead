using System.Net;
using System.Text.Json;

namespace Meshstead.Plugins.HomeAssistant;

/// <summary>
/// Home Assistant's REST API, through the client the core gives a connection: its <c>BaseAddress</c> is the connection's recorded
/// origin, and the core signs each request and refuses anything sent elsewhere (that is the real check). Paths here are relative to the
/// origin, so a request can only name a path at it.
/// </summary>
internal static class HaApi
{
    /// <summary>Answers <c>{"message": "API running."}</c> to a token it accepts.</summary>
    public const string Root = "api/";

    /// <summary>The instance's configuration: <c>location_name</c> is the home's name.</summary>
    public const string Config = "api/config";

    /// <summary>
    /// GETs <paramref name="path"/> and reads the answer: its status, and its body as JSON when the status is a success and the body is
    /// JSON (else null). The body is read whole, so the core's cap on a response's size holds.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is absolute or rooted, so could name another place.</exception>
    public static async Task<HaAnswer> GetAsync(HttpClient http, string path, CancellationToken ct)
    {
        if (!Uri.TryCreate(path, UriKind.Relative, out _) || path.StartsWith('/') || path.StartsWith('\\'))
            throw new ArgumentException("A Home Assistant path is relative to the connection's address.", nameof(path));

        using var response = await http.GetAsync(path, ct);
        if (!response.IsSuccessStatusCode) return new HaAnswer(response.StatusCode, null);
        var body = await response.Content.ReadAsByteArrayAsync(ct);
        try
        {
            using var json = JsonDocument.Parse(body);
            return new HaAnswer(response.StatusCode, json.RootElement.Clone());
        }
        catch (JsonException)
        {
            return new HaAnswer(response.StatusCode, null);
        }
    }

    /// <summary>The text of <paramref name="name"/> in a JSON object, or null when it is not there or is not text.</summary>
    public static string? Text(JsonElement? json, string name) =>
        json is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>What Home Assistant answered: the status, and the JSON body of a success (null when it had none, or it was not JSON).</summary>
internal readonly record struct HaAnswer(HttpStatusCode Status, JsonElement? Json);
