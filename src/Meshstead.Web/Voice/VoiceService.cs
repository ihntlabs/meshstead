using Marten;
using Meshstead.Providers;
using Meshstead.Voice;

namespace Meshstead.Web.Voice;

public sealed record VoiceResolution(VoiceSettings Settings, VoiceProviderTarget Target, long MaxAudioBytes);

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

    public async Task<(VoiceFailureKind? Failure, string? Error, VoiceResolution? Resolution)> ResolveSttAsync(
        VoiceSettings? settings,
        CancellationToken ct)
    {
        if (settings is not { SttEnabled: true })
            return (VoiceFailureKind.NotEnabled, "Speech-to-text is not enabled for this organization.", null);

        var target = await ResolveProviderAsync(settings.SttProvider, ct);
        if (target is null)
            return (VoiceFailureKind.ProviderUnavailable, "Configured speech-to-text provider is unavailable.", null);

        var maxBytes = settings.MaxAudioBytes > 0 ? settings.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;
        return (null, null, new VoiceResolution(settings, target, maxBytes));
    }

    public async Task<(VoiceFailureKind? Failure, string? Error, VoiceResolution? Resolution)> ResolveTtsAsync(
        VoiceSettings? settings,
        CancellationToken ct)
    {
        if (settings is not { TtsEnabled: true })
            return (VoiceFailureKind.NotEnabled, "Text-to-speech is not enabled for this organization.", null);

        var target = await ResolveProviderAsync(settings.TtsProvider, ct);
        if (target is null)
            return (VoiceFailureKind.ProviderUnavailable, "Configured text-to-speech provider is unavailable.", null);

        var maxBytes = settings.MaxAudioBytes > 0 ? settings.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;
        return (null, null, new VoiceResolution(settings, target, maxBytes));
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
        var (failure, error, resolution) = await ResolveSttAsync(settings, ct);
        if (resolution is null)
            return new(null, failure, error);

        return await TranscribeAsync(
            resolution,
            audioStream,
            audioLength,
            fileName,
            contentType,
            modelOverride,
            language,
            prompt,
            responseFormat,
            ct);
    }

    public async Task<VoiceOperationResult<VoiceTranscriptionResult>> TranscribeAsync(
        VoiceResolution resolution,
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
        var maxBytes = resolution.MaxAudioBytes;
        if (audioLength.HasValue && audioLength.Value > maxBytes)
            return new(null, VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {maxBytes} bytes.");

        Stream streamToSend = audioStream;
        MemoryStream? buffered = null;
        if (!audioLength.HasValue || !audioStream.CanSeek)
        {
            buffered = new MemoryStream();
            var buffer = new byte[16 * 1024];
            long total = 0;
            int read;
            while ((read = await audioStream.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    await buffered.DisposeAsync();
                    return new(null, VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {maxBytes} bytes.");
                }
                buffered.Write(buffer, 0, read);
            }
            buffered.Position = 0;
            streamToSend = buffered;
        }

        try
        {
            var model = !string.IsNullOrWhiteSpace(modelOverride)
                ? modelOverride.Trim()
                : (!string.IsNullOrWhiteSpace(resolution.Settings.SttModel) ? resolution.Settings.SttModel : VoiceSettings.DefaultSttModel);

            var result = await client.TranscribeAsync(
                new VoiceTranscriptionRequest(resolution.Target, streamToSend, fileName, contentType, model, language, prompt, responseFormat),
                ct);
            return new(result);
        }
        catch (VoiceClientException ex)
        {
            return new(null, VoiceFailureKind.UpstreamError, ex.Message, ex.StatusCode);
        }
        finally
        {
            if (buffered is not null)
                await buffered.DisposeAsync();
        }
    }

    public async Task<VoiceOperationResult<VoiceSpeechResult>> SpeakAsync(
        VoiceResolution resolution,
        string input,
        string? modelOverride,
        string? voiceOverride,
        string? responseFormat,
        double? speed,
        CancellationToken ct)
    {
        var model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : (!string.IsNullOrWhiteSpace(resolution.Settings.TtsModel) ? resolution.Settings.TtsModel : VoiceSettings.DefaultTtsModel);

        var voice = !string.IsNullOrWhiteSpace(voiceOverride)
            ? voiceOverride.Trim()
            : (!string.IsNullOrWhiteSpace(resolution.Settings.TtsVoice) ? resolution.Settings.TtsVoice : VoiceSettings.DefaultTtsVoice);

        var format = string.IsNullOrWhiteSpace(responseFormat) ? "mp3" : responseFormat.Trim().ToLowerInvariant();

        try
        {
            var result = await client.SpeakAsync(
                new VoiceSpeechRequest(resolution.Target, input, model, voice, format, speed, resolution.MaxAudioBytes),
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
