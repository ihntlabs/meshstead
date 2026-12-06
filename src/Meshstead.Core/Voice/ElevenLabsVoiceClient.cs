using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;

namespace Meshstead.Voice;

/// <summary>
/// Calls ElevenLabs native TTS (<c>POST /v1/text-to-speech/{voice_id}</c>) and Scribe STT
/// (<c>POST /v1/speech-to-text</c>) endpoints using <see cref="HttpClient"/>.
/// </summary>
public sealed class ElevenLabsVoiceClient(HttpClient http) : IVoiceClient
{
    public async Task<VoiceTranscriptionResult> TranscribeAsync(VoiceTranscriptionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Target.ApiKey))
            throw new VoiceClientException("ElevenLabs API key is not configured.");

        var baseUrl = VoiceHttpHelpers.ValidateBaseUrl(
            string.IsNullOrWhiteSpace(request.Target.BaseUrl) ? VoiceSettings.DefaultElevenLabsBaseUrl : request.Target.BaseUrl);
        var endpoint = baseUrl + "/speech-to-text";

        using var form = new MultipartFormDataContent();
        using var fileContent = new StreamContent(request.AudioStream);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.ContentType, out var parsedMediaType)
            ? parsedMediaType
            : new MediaTypeHeaderValue("application/octet-stream");

        var fileName = VoiceHttpHelpers.SanitizeFileName(request.FileName);
        var modelId = string.IsNullOrWhiteSpace(request.Model) ? VoiceSettings.DefaultElevenLabsSttModel : request.Model.Trim();

        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(modelId), "model_id");

        if (!string.IsNullOrWhiteSpace(request.Language))
            form.Add(new StringContent(request.Language.Trim()), "language_code");

        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        message.Headers.TryAddWithoutValidation("xi-api-key", request.Target.ApiKey.Trim());

        using var response = await VoiceHttpHelpers.SendAsync(http, message, "Transcription", ct);
        var rawBytes = await VoiceHttpHelpers.ReadBoundedBytesAsync(response.Content, VoiceSettings.MaxTranscriptionResponseBytes, "Transcription", ct);
        var rawBody = Encoding.UTF8.GetString(rawBytes);
        var responseContentType = response.Content.Headers.ContentType?.ToString();

        var text = VoiceHttpHelpers.ExtractTranscribedText(rawBody);
        return new VoiceTranscriptionResult(text, rawBody, responseContentType ?? "application/json");
    }

    public async Task<VoiceSpeechResult> SpeakAsync(VoiceSpeechRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Target.ApiKey))
            throw new VoiceClientException("ElevenLabs API key is not configured.");
        if (string.IsNullOrWhiteSpace(request.Voice))
            throw new VoiceClientException("ElevenLabs voice ID is not configured.");

        var baseUrl = VoiceHttpHelpers.ValidateBaseUrl(
            string.IsNullOrWhiteSpace(request.Target.BaseUrl) ? VoiceSettings.DefaultElevenLabsBaseUrl : request.Target.BaseUrl);

        var format = string.IsNullOrWhiteSpace(request.ResponseFormat) ? "mp3" : request.ResponseFormat.Trim().ToLowerInvariant();
        if (!VoiceSettings.SupportedSpeechFormats.Contains(format))
            throw new VoiceClientException($"Unsupported speech response format '{format}'.");

        var (outputFormat, contentType) = format switch
        {
            "opus" => ("opus_48000_64", "audio/opus"),
            "pcm" => ("pcm_24000", "audio/pcm"),
            _ => ("mp3_44100_128", "audio/mpeg"),
        };

        var voiceId = Uri.EscapeDataString(request.Voice.Trim());
        var endpoint = $"{baseUrl}/text-to-speech/{voiceId}?output_format={outputFormat}";
        var modelId = string.IsNullOrWhiteSpace(request.Model) ? VoiceSettings.DefaultElevenLabsTtsModel : request.Model.Trim();
        var maxBytes = request.MaxAudioBytes > 0 ? request.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;

        ElevenLabsVoiceSettings? voiceSettings = request.Speed is { } speed
            ? new ElevenLabsVoiceSettings(Math.Clamp(speed, 0.7, 1.2))
            : null;

        var payload = new ElevenLabsSpeechPayload(request.Input, modelId, voiceSettings);

        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload)
        };
        message.Headers.TryAddWithoutValidation("xi-api-key", request.Target.ApiKey.Trim());
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(contentType));

        using var response = await VoiceHttpHelpers.SendAsync(http, message, "Speech synthesis", ct);
        var bytes = await VoiceHttpHelpers.ReadBoundedBytesAsync(response.Content, maxBytes, "Speech synthesis", ct);
        return new VoiceSpeechResult(bytes, contentType);
    }

    private sealed record ElevenLabsVoiceSettings(
        [property: JsonPropertyName("speed")] double Speed);

    private sealed record ElevenLabsSpeechPayload(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("model_id")] string ModelId,
        [property: JsonPropertyName("voice_settings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ElevenLabsVoiceSettings? VoiceSettings);
}
