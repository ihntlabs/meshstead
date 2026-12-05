using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Voice;

/// <summary>
/// Calls OpenAI-compatible <c>/audio/transcriptions</c> and <c>/audio/speech</c> endpoints using <see cref="HttpClient"/>.
/// </summary>
public sealed class OpenAiVoiceClient(HttpClient http) : IVoiceClient
{
    public async Task<VoiceTranscriptionResult> TranscribeAsync(VoiceTranscriptionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var baseUrl = ValidateBaseUrl(request.Target.BaseUrl);
        var endpoint = baseUrl + "/audio/transcriptions";

        using var form = new MultipartFormDataContent();
        using var fileContent = new StreamContent(request.AudioStream);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.ContentType, out var parsedMediaType)
            ? parsedMediaType
            : new MediaTypeHeaderValue("application/octet-stream");

        var fileName = SanitizeFileName(request.FileName);
        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(request.Model), "model");

        if (!string.IsNullOrWhiteSpace(request.Language))
            form.Add(new StringContent(request.Language), "language");
        if (!string.IsNullOrWhiteSpace(request.Prompt))
            form.Add(new StringContent(request.Prompt), "prompt");
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat))
            form.Add(new StringContent(request.ResponseFormat), "response_format");

        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        ApplyAuth(message, request.Target.ApiKey);

        using var response = await SendAsync(message, "Transcription", ct);
        var rawBytes = await ReadBoundedBytesAsync(response.Content, VoiceSettings.MaxTranscriptionResponseBytes, "Transcription", ct);
        var rawBody = Encoding.UTF8.GetString(rawBytes);
        var responseContentType = response.Content.Headers.ContentType?.ToString();

        var isPlainFormat = request.ResponseFormat is "text" or "srt" or "vtt";
        if (isPlainFormat)
            return new VoiceTranscriptionResult(rawBody.Trim(), rawBody, responseContentType ?? "text/plain; charset=utf-8");

        var text = ExtractTranscribedText(rawBody);
        return new VoiceTranscriptionResult(text, rawBody, responseContentType ?? "application/json");
    }

    public async Task<VoiceSpeechResult> SpeakAsync(VoiceSpeechRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var baseUrl = ValidateBaseUrl(request.Target.BaseUrl);
        var endpoint = baseUrl + "/audio/speech";

        var format = string.IsNullOrWhiteSpace(request.ResponseFormat) ? "mp3" : request.ResponseFormat.Trim().ToLowerInvariant();
        if (!VoiceSettings.SupportedSpeechFormats.Contains(format))
            throw new VoiceClientException($"Unsupported speech response format '{format}'.");

        var maxBytes = request.MaxAudioBytes > 0 ? request.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;

        var payload = new SpeechPayload(
            request.Model,
            request.Input,
            request.Voice,
            format,
            request.Speed);

        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload)
        };
        ApplyAuth(message, request.Target.ApiKey);

        using var response = await SendAsync(message, "Speech synthesis", ct);
        var bytes = await ReadBoundedBytesAsync(response.Content, maxBytes, "Speech synthesis", ct);
        var contentType = MapAudioContentType(format);
        return new VoiceSpeechResult(bytes, contentType);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, string operation, CancellationToken ct)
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

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, long maxBytes, string operation, CancellationToken ct)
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

    private static string ValidateBaseUrl(string? baseUrl)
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

    private static string SanitizeFileName(string? rawName)
    {
        var name = string.IsNullOrWhiteSpace(rawName) ? "audio.webm" : Path.GetFileName(rawName);
        var clean = new string(name.Where(c => c >= ' ' && c != '"' && c != '\\').ToArray()).Trim();
        return string.IsNullOrEmpty(clean) ? "audio.webm" : clean;
    }

    private static void ApplyAuth(HttpRequestMessage message, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    private static string ExtractTranscribedText(string rawBody)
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

    private static string MapAudioContentType(string format) => format switch
    {
        "mp3" => "audio/mpeg",
        "opus" => "audio/opus",
        "aac" => "audio/aac",
        "flac" => "audio/flac",
        "wav" => "audio/wav",
        "pcm" => "audio/pcm",
        _ => "audio/mpeg"
    };

    private sealed record SpeechPayload(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string Input,
        [property: JsonPropertyName("voice")] string Voice,
        [property: JsonPropertyName("response_format")] string ResponseFormat,
        [property: JsonPropertyName("speed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Speed);
}
