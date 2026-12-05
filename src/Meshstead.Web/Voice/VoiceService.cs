using Marten;
using Meshstead.Providers;
using Meshstead.Voice;

namespace Meshstead.Web.Voice;

public sealed record VoiceResolution(VoiceSettings Settings, VoiceProviderTarget Target);

public enum VoiceFailureKind
{
    NotEnabled,
    ProviderUnavailable,
    AudioTooLarge,
    UpstreamError,
}

public sealed record VoiceOperationResult<T>(
    T? Value,
    VoiceFailureKind? FailureKind = null,
    string? ErrorMessage = null,
    int? UpstreamStatus = null)
{
    public bool Succeeded => FailureKind is null && Value is not null;
}

/// <summary>
/// Resolves per-org <see cref="VoiceSettings"/> and <see cref="ProviderDirectory"/> credentials,
/// and executes STT/TTS calls through <see cref="IVoiceClient"/>.
/// </summary>
public sealed class VoiceService(
    IDocumentStore store,
    ProviderDirectory providers,
    IVoiceClient client)
{
    public async Task<VoiceSettings?> GetSettingsAsync(Guid orgId, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(orgId), ct);
    }

    public async Task<VoiceOperationResult<VoiceTranscriptionResult>> TranscribeAsync(
        Guid orgId,
        Stream audioStream,
        long? audioLength,
        string fileName,
        string contentType,
        string? modelOverride,
        string? language,
        string? prompt,
        string? responseFormat,
        CancellationToken ct)
    {
        var settings = await GetSettingsAsync(orgId, ct);
        if (settings is not { SttEnabled: true })
            return new(null, VoiceFailureKind.NotEnabled, "Speech-to-text is not enabled for this organization.");

        var maxBytes = settings.MaxAudioBytes > 0 ? settings.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;
        if (audioLength.HasValue && audioLength.Value > maxBytes)
            return new(null, VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {maxBytes} bytes.");

        var target = await ResolveProviderAsync(settings.SttProvider, ct);
        if (target is null)
            return new(null, VoiceFailureKind.ProviderUnavailable, "Configured speech-to-text provider is unavailable.");

        var model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : (!string.IsNullOrWhiteSpace(settings.SttModel) ? settings.SttModel : VoiceSettings.DefaultSttModel);

        try
        {
            var result = await client.TranscribeAsync(
                new VoiceTranscriptionRequest(target, audioStream, fileName, contentType, model, language, prompt, responseFormat),
                ct);
            return new(result);
        }
        catch (VoiceClientException ex)
        {
            return new(null, VoiceFailureKind.UpstreamError, ex.Message, ex.StatusCode);
        }
    }

    public async Task<VoiceOperationResult<VoiceSpeechResult>> SpeakAsync(
        Guid orgId,
        string input,
        string? modelOverride,
        string? voiceOverride,
        string? responseFormat,
        double? speed,
        CancellationToken ct)
    {
        var settings = await GetSettingsAsync(orgId, ct);
        if (settings is not { TtsEnabled: true })
            return new(null, VoiceFailureKind.NotEnabled, "Text-to-speech is not enabled for this organization.");

        var target = await ResolveProviderAsync(settings.TtsProvider, ct);
        if (target is null)
            return new(null, VoiceFailureKind.ProviderUnavailable, "Configured text-to-speech provider is unavailable.");

        var model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : (!string.IsNullOrWhiteSpace(settings.TtsModel) ? settings.TtsModel : VoiceSettings.DefaultTtsModel);

        var voice = !string.IsNullOrWhiteSpace(voiceOverride)
            ? voiceOverride.Trim()
            : (!string.IsNullOrWhiteSpace(settings.TtsVoice) ? settings.TtsVoice : VoiceSettings.DefaultTtsVoice);

        var format = string.IsNullOrWhiteSpace(responseFormat) ? "mp3" : responseFormat.Trim();

        try
        {
            var result = await client.SpeakAsync(
                new VoiceSpeechRequest(target, input, model, voice, format, speed),
                ct);
            return new(result);
        }
        catch (VoiceClientException ex)
        {
            return new(null, VoiceFailureKind.UpstreamError, ex.Message, ex.StatusCode);
        }
    }

    private async Task<VoiceProviderTarget?> ResolveProviderAsync(string? providerName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            return null;

        var resolved = await providers.FindAsync(providerName.Trim(), ct);
        if (resolved is not { Kind: ProviderKinds.OpenAiCompatible, KeyUnreadable: false, BaseUrl: { Length: > 0 } baseUrl })
            return null;

        return new VoiceProviderTarget(baseUrl, resolved.ApiKey);
    }
}
