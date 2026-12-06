using System.Text.Json;

namespace Meshstead.Voice;

internal static class VoiceHttpHelpers
{
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage message, string operation, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new VoiceClientException($"{operation} request timed out.");
        }
        catch (Exception)
        {
            // Never include raw exception details or request URIs/keys in member-facing errors.
            throw new VoiceClientException($"{operation} request could not reach the provider.");
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new VoiceClientException($"{operation} provider returned HTTP {status}.", status);
        }

        return response;
    }

    public static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, long maxBytes, string operation, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            throw new VoiceClientException($"{operation} response exceeded maximum allowed size of {maxBytes} bytes.");

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new VoiceClientException($"{operation} response exceeded maximum allowed size of {maxBytes} bytes.");
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    public static string ValidateBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new VoiceClientException("Voice provider base URL is not configured.");

        var trimmed = baseUrl.Trim();
        if (trimmed.IndexOfAny(['@', '?', '#']) >= 0
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new VoiceClientException("Voice provider base URL is invalid.");
        }

        return trimmed.TrimEnd('/');
    }

    public static string SanitizeFileName(string? rawName)
    {
        var name = string.IsNullOrWhiteSpace(rawName) ? "audio.webm" : Path.GetFileName(rawName);
        var clean = new string(name.Where(c => c >= ' ' && c != '"' && c != '\\').ToArray()).Trim();
        return string.IsNullOrEmpty(clean) ? "audio.webm" : clean;
    }

    public static string ExtractTranscribedText(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return "";

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("text", out var textEl)
                && textEl.ValueKind == JsonValueKind.String)
            {
                return textEl.GetString() ?? "";
            }
        }
        catch (JsonException)
        {
            // Provider returned plain text despite JSON default.
        }

        return rawBody.Trim();
    }

    public static string MapAudioContentType(string format) => format switch
    {
        "mp3" => "audio/mpeg",
        "opus" => "audio/opus",
        "aac" => "audio/aac",
        "flac" => "audio/flac",
        "wav" => "audio/wav",
        "pcm" => "audio/pcm",
        _ => "audio/mpeg"
    };
}
