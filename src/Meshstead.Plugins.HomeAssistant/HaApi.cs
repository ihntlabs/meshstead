using System.Net;
using System.Text.Json;

namespace Meshstead.Plugins.HomeAssistant;

/// <summary>
/// Home Assistant's REST API, through the client the core gives a connection: its <c>BaseAddress</c> is the connection's recorded
/// origin, and the core signs each request and refuses anything sent elsewhere (that is the real check). Every path here starts with
/// <c>api/</c>, so a request can only name a path at the origin.
/// </summary>
internal static class HaApi
{
    /// <summary>Answers <c>{"message": "API running."}</c> to a token it accepts.</summary>
    public const string Root = "api/";

    /// <summary>The instance's configuration: <c>location_name</c> is the home's name.</summary>
    public const string Config = "api/config";

    /// <summary>
    /// GETs <paramref name="path"/> and reads the answer: its status, and its body as JSON when the status is a success and the body is
    /// JSON (else null). The body is read whole (buffered), so the client's <c>MaxResponseContentBufferSize</c> caps it.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> does not start with <c>api/</c>, so could name another place.</exception>
    public static async Task<HaAnswer> GetAsync(HttpClient http, string path, CancellationToken ct)
    {
        // Every Home Assistant REST path starts with api/. A text that does can't be absolute or name another host (a leading space,
        // say, which HttpClient trims before reading "//host/..." as another host), and ".." can't climb above the origin's root.
        if (!path.StartsWith("api/", StringComparison.Ordinal))
            throw new ArgumentException("A Home Assistant path starts with api/.", nameof(path));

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

    /// <summary>
    /// The text of <paramref name="name"/> in a JSON object, or null when it is not there, is not text, or is not text a string can hold
    /// (an escaped half of a surrogate pair, which <see cref="JsonElement.GetString"/> refuses by throwing).
    /// </summary>
    public static string? Text(JsonElement? json, string name)
    {
        if (json is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>What Home Assistant answered: the status, and the JSON body of a success (null when it had none, or it was not JSON).</summary>
internal readonly record struct HaAnswer(HttpStatusCode Status, JsonElement? Json);
