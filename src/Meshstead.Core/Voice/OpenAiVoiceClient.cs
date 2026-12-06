using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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
        var baseUrl = VoiceHttpHelpers.ValidateBaseUrl(request.Target.BaseUrl);
        var endpoint = baseUrl + "/audio/transcriptions";

        using var form = new MultipartFormDataContent();
        using var fileContent = new StreamContent(request.AudioStream);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.ContentType, out var parsedMediaType)
            ? parsedMediaType
            : new MediaTypeHeaderValue("application/octet-stream");

        var fileName = VoiceHttpHelpers.SanitizeFileName(request.FileName);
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

        using var response = await VoiceHttpHelpers.SendAsync(http, message, "Transcription", ct);
        var rawBytes = await VoiceHttpHelpers.ReadBoundedBytesAsync(response.Content, VoiceSettings.MaxTranscriptionResponseBytes, "Transcription", ct);
        var rawBody = Encoding.UTF8.GetString(rawBytes);
        var responseContentType = response.Content.Headers.ContentType?.ToString();

        var isPlainFormat = request.ResponseFormat is "text" or "srt" or "vtt";
        if (isPlainFormat)
            return new VoiceTranscriptionResult(rawBody.Trim(), rawBody, responseContentType ?? "text/plain; charset=utf-8");

        var text = VoiceHttpHelpers.ExtractTranscribedText(rawBody);
        return new VoiceTranscriptionResult(text, rawBody, responseContentType ?? "application/json");
    }

    public async Task<VoiceSpeechResult> SpeakAsync(VoiceSpeechRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var baseUrl = VoiceHttpHelpers.ValidateBaseUrl(request.Target.BaseUrl);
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

        using var response = await VoiceHttpHelpers.SendAsync(http, message, "Speech synthesis", ct);
        var bytes = await VoiceHttpHelpers.ReadBoundedBytesAsync(response.Content, maxBytes, "Speech synthesis", ct);
        var contentType = VoiceHttpHelpers.MapAudioContentType(format);
        return new VoiceSpeechResult(bytes, contentType);
    }

    private static void ApplyAuth(HttpRequestMessage message, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    private sealed record SpeechPayload(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string Input,
        [property: JsonPropertyName("voice")] string Voice,
        [property: JsonPropertyName("response_format")] string ResponseFormat,
        [property: JsonPropertyName("speed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Speed);
}
