using System.Diagnostics;
using Marten;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Voice;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Voice;

public sealed record VoiceResolution(VoiceSettings Settings, VoiceProviderTarget Target, long MaxAudioBytes);

public enum VoiceFailureKind
{
    NotEnabled,
    ProviderUnavailable,
    AudioTooLarge,
    UpstreamError,
    SpendCapExceeded,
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
/// Resolves per-org <see cref="VoiceSettings"/> (falling back to <see cref="VoiceDefaults"/>),
/// <see cref="ProviderDirectory"/> credentials, and executes STT/TTS calls through <see cref="IVoiceClient"/>.
/// </summary>
public sealed class VoiceService(
    IDocumentStore store,
    ProviderDirectory providers,
    ISecretProtector protector,
    VoiceDefaults defaults,
    IVoiceClient client,
    ISpendCapEnforcer? spendCaps = null)
{
    private readonly ISpendCapEnforcer _spendCaps = spendCaps ?? NoSpendCapEnforcer.Instance;
    public async Task<VoiceSettings?> GetSettingsAsync(Guid orgId, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var stored = await session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(orgId), ct);
        return GetEffectiveSettings(stored);
    }

    public VoiceSettings? GetEffectiveSettings(VoiceSettings? stored)
    {
        if (stored is not null)
            return stored;

        if (!defaults.HasAnyConfig)
            return null;

        var sttKind = VoiceProviderKinds.Normalize(defaults.SttKind);
        var ttsKind = VoiceProviderKinds.Normalize(defaults.TtsKind);

        return new VoiceSettings
        {
            SttEnabled = defaults.SttEnabled,
            SttKind = sttKind,
            SttProvider = defaults.SttProvider,
            SttBaseUrl = defaults.SttBaseUrl,
            SttModel = defaults.SttModel ?? VoiceSettings.DefaultSttModelFor(sttKind),
            TtsEnabled = defaults.TtsEnabled,
            TtsKind = ttsKind,
            TtsProvider = defaults.TtsProvider,
            TtsBaseUrl = defaults.TtsBaseUrl,
            TtsModel = defaults.TtsModel ?? VoiceSettings.DefaultTtsModelFor(ttsKind),
            TtsVoice = defaults.TtsVoice ?? VoiceSettings.DefaultTtsVoiceFor(ttsKind),
            MaxAudioBytes = defaults.MaxAudioBytes is > 0 ? defaults.MaxAudioBytes.Value : VoiceSettings.DefaultMaxAudioBytes,
        };
    }

    public bool HasEffectiveKey(VoiceSettings? existing, string kind, bool isTts)
    {
        var normalized = VoiceProviderKinds.Normalize(kind);
        if (existing is not null)
        {
            var existingKind = VoiceProviderKinds.Normalize(isTts ? existing.TtsKind : existing.SttKind);
            var protectedKey = isTts ? existing.TtsProtectedKey : existing.SttProtectedKey;
            if (existingKind == normalized && !string.IsNullOrEmpty(protectedKey))
                return true;
        }

        return !string.IsNullOrWhiteSpace(defaults.EffectiveApiKey(normalized, isTts));
    }

    public VoiceAdminView ToAdminView(VoiceSettings? stored)
    {
        var effective = GetEffectiveSettings(stored);
        if (effective is null)
        {
            return new VoiceAdminView(
                false,
                VoiceProviderKinds.Browser,
                null,
                null,
                false,
                null,
                "",
                false,
                VoiceProviderKinds.Edge,
                null,
                null,
                false,
                null,
                "",
                VoiceSettings.DefaultEdgeTtsVoice,
                VoiceSettings.DefaultMaxAudioBytes,
                false,
                null);
        }

        var sttKind = VoiceProviderKinds.Normalize(effective.SttKind);
        var ttsKind = VoiceProviderKinds.Normalize(effective.TtsKind);

        var (sttKeySet, sttKeyLast4) = DescribeKey(stored?.SttProtectedKey, stored?.SttKeyLast4, stored?.SttKind, sttKind, isTts: false);
        var (ttsKeySet, ttsKeyLast4) = DescribeKey(stored?.TtsProtectedKey, stored?.TtsKeyLast4, stored?.TtsKind, ttsKind, isTts: true);

        return new VoiceAdminView(
            effective.SttEnabled,
            sttKind,
            effective.SttProvider,
            effective.SttBaseUrl,
            sttKeySet,
            sttKeyLast4,
            effective.SttModel ?? VoiceSettings.DefaultSttModelFor(sttKind),
            effective.TtsEnabled,
            ttsKind,
            effective.TtsProvider,
            effective.TtsBaseUrl,
            ttsKeySet,
            ttsKeyLast4,
            effective.TtsModel ?? VoiceSettings.DefaultTtsModelFor(ttsKind),
            effective.TtsVoice ?? VoiceSettings.DefaultTtsVoiceFor(ttsKind),
            effective.MaxAudioBytes > 0 ? effective.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes,
            stored is null && defaults.HasAnyConfig,
            stored?.UpdatedAt);
    }

    public async Task<(VoiceFailureKind? Failure, string? Error, VoiceResolution? Resolution)> ResolveSttAsync(
        VoiceSettings? settings,
        CancellationToken ct)
    {
        var effective = GetEffectiveSettings(settings);
        if (effective is not { SttEnabled: true })
            return (VoiceFailureKind.NotEnabled, "Speech-to-text is not enabled for this organization.", null);

        var kind = VoiceProviderKinds.Normalize(effective.SttKind);
        var (target, error) = await ResolveTargetAsync(
            kind,
            effective.SttProvider,
            effective.SttBaseUrl,
            effective.SttProtectedKey,
            isTts: false,
            ct);
        if (target is null)
            return (VoiceFailureKind.ProviderUnavailable, error ?? "Configured speech-to-text provider is unavailable.", null);

        var maxBytes = effective.MaxAudioBytes > 0 ? effective.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;
        return (null, null, new VoiceResolution(effective, target, maxBytes));
    }

    public async Task<(VoiceFailureKind? Failure, string? Error, VoiceResolution? Resolution)> ResolveTtsAsync(
        VoiceSettings? settings,
        CancellationToken ct)
    {
        var effective = GetEffectiveSettings(settings);
        if (effective is not { TtsEnabled: true })
            return (VoiceFailureKind.NotEnabled, "Text-to-speech is not enabled for this organization.", null);

        var kind = VoiceProviderKinds.Normalize(effective.TtsKind);
        var (target, error) = await ResolveTargetAsync(
            kind,
            effective.TtsProvider,
            effective.TtsBaseUrl,
            effective.TtsProtectedKey,
            isTts: true,
            ct);
        if (target is null)
            return (VoiceFailureKind.ProviderUnavailable, error ?? "Configured text-to-speech provider is unavailable.", null);

        var maxBytes = effective.MaxAudioBytes > 0 ? effective.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;
        return (null, null, new VoiceResolution(effective, target, maxBytes));
    }

    public async Task<VoiceOperationResult<VoiceTranscriptionResult>> TranscribeAsync(
        Guid orgId,
        Guid? personId,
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
            orgId,
            personId,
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
        Guid orgId,
        Guid? personId,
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

        var capVerdict = await CheckSpendCapAsync(orgId, personId, resolution, modelOverride, isTts: false, ct);
        if (capVerdict.Blocked)
            return new(null, VoiceFailureKind.SpendCapExceeded, capVerdict.ApiMessage);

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
            var kind = VoiceProviderKinds.Normalize(resolution.Settings.SttKind);
            var model = !string.IsNullOrWhiteSpace(modelOverride)
                ? modelOverride.Trim()
                : (!string.IsNullOrWhiteSpace(resolution.Settings.SttModel)
                    ? resolution.Settings.SttModel
                    : VoiceSettings.DefaultSttModelFor(kind));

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
        Guid orgId,
        Guid? personId,
        string input,
        string? modelOverride,
        string? voiceOverride,
        string? responseFormat,
        double? speed,
        CancellationToken ct)
    {
        var capVerdict = await CheckSpendCapAsync(orgId, personId, resolution, modelOverride, isTts: true, ct);
        if (capVerdict.Blocked)
            return new(null, VoiceFailureKind.SpendCapExceeded, capVerdict.ApiMessage);

        var kind = VoiceProviderKinds.Normalize(resolution.Settings.TtsKind);
        var model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : (!string.IsNullOrWhiteSpace(resolution.Settings.TtsModel)
                ? resolution.Settings.TtsModel
                : VoiceSettings.DefaultTtsModelFor(kind));

        var voice = !string.IsNullOrWhiteSpace(voiceOverride)
            ? voiceOverride.Trim()
            : (!string.IsNullOrWhiteSpace(resolution.Settings.TtsVoice)
                ? resolution.Settings.TtsVoice
                : VoiceSettings.DefaultTtsVoiceFor(kind));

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

    private Task<SpendCapVerdict> CheckSpendCapAsync(
        Guid orgId,
        Guid? personId,
        VoiceResolution resolution,
        string? modelOverride,
        bool isTts,
        CancellationToken ct)
    {
        var target = resolution.Target;
        var kind = VoiceProviderKinds.Normalize(isTts ? resolution.Settings.TtsKind : resolution.Settings.SttKind);
        if (kind is VoiceProviderKinds.Browser or VoiceProviderKinds.Edge
            || LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(target.BaseUrl))
            return Task.FromResult(SpendCapVerdict.Permit);

        var effectiveModel = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : (isTts
                ? (!string.IsNullOrWhiteSpace(resolution.Settings.TtsModel) ? resolution.Settings.TtsModel : VoiceSettings.DefaultTtsModelFor(kind))
                : (!string.IsNullOrWhiteSpace(resolution.Settings.SttModel) ? resolution.Settings.SttModel : VoiceSettings.DefaultSttModelFor(kind)));

        return _spendCaps.CheckAsync(
            orgId,
            personId,
            target.ProviderSlug ?? target.Kind,
            effectiveModel,
            ct,
            providerKind: target.ResolvedKind ?? target.Kind,
            providerBaseUrl: target.BaseUrl);
    }

    public async Task<VoiceTestView> TestAsync(TestVoiceRequest req, VoiceSettings? existing, CancellationToken ct)
    {
        var isTts = string.Equals(req.Mode, "tts", StringComparison.OrdinalIgnoreCase);
        var kind = VoiceProviderKinds.Normalize(req.Kind);

        if (isTts ? !VoiceProviderKinds.IsValidTts(kind) : !VoiceProviderKinds.IsValidStt(kind))
            return new VoiceTestView(false, null, 0, null, $"Unsupported voice provider kind '{kind}'.");

        if (!isTts && kind == VoiceProviderKinds.Browser)
            return new VoiceTestView(true, 200, 0, null, null);

        string? protectedKey = null;
        string? suppliedKey = TrimOrNull(req.ApiKey);
        if (suppliedKey is null && existing is not null)
        {
            var existingKind = VoiceProviderKinds.Normalize(isTts ? existing.TtsKind : existing.SttKind);
            if (existingKind == kind)
                protectedKey = isTts ? existing.TtsProtectedKey : existing.SttProtectedKey;
        }

        VoiceProviderTarget? target;
        string? error;
        if (suppliedKey is not null && kind != VoiceProviderKinds.Provider && kind != VoiceProviderKinds.Edge)
        {
            var baseUrl = kind == VoiceProviderKinds.ElevenLabs
                ? (TrimOrNull(req.BaseUrl) ?? VoiceSettings.DefaultElevenLabsBaseUrl)
                : TrimOrNull(req.BaseUrl);
            if (baseUrl is null)
                return new VoiceTestView(false, null, 0, null, "Base URL is required.");

            target = new VoiceProviderTarget(baseUrl, suppliedKey, kind);
        }
        else
        {
            (target, error) = await ResolveTargetAsync(kind, req.Provider, req.BaseUrl, protectedKey, isTts, ct);
            if (target is null)
                return new VoiceTestView(false, null, 0, null, error ?? "Voice provider is not configured.");
        }

        var sw = Stopwatch.StartNew();
        try
        {
            if (isTts)
            {
                var model = TrimOrNull(req.Model) ?? VoiceSettings.DefaultTtsModelFor(kind);
                var voice = TrimOrNull(req.Voice) ?? VoiceSettings.DefaultTtsVoiceFor(kind);
                var result = await client.SpeakAsync(
                    new VoiceSpeechRequest(target, "Hello from Meshstead.", model, voice, "mp3", MaxAudioBytes: VoiceSettings.DefaultMaxAudioBytes),
                    ct);
                return new VoiceTestView(true, 200, sw.ElapsedMilliseconds, result.Audio.Length, null);
            }
            else
            {
                var model = TrimOrNull(req.Model) ?? VoiceSettings.DefaultSttModelFor(kind);
                await using var wav = new MemoryStream(CreateSilentWavBytes());
                await client.TranscribeAsync(
                    new VoiceTranscriptionRequest(target, wav, "test.wav", "audio/wav", model, ResponseFormat: "json"),
                    ct);
                return new VoiceTestView(true, 200, sw.ElapsedMilliseconds, null, null);
            }
        }
        catch (VoiceClientException ex)
        {
            return new VoiceTestView(false, ex.StatusCode, sw.ElapsedMilliseconds, null, ex.Message);
        }
    }

    private (bool KeySet, string? KeyLast4) DescribeKey(
        string? protectedKey,
        string? storedLast4,
        string? storedKind,
        string activeKind,
        bool isTts)
    {
        if (activeKind is VoiceProviderKinds.Provider or VoiceProviderKinds.Edge)
            return (false, null);

        var normalizedStoredKind = VoiceProviderKinds.Normalize(storedKind);
        if (normalizedStoredKind == activeKind && !string.IsNullOrEmpty(protectedKey))
            return (true, storedLast4);

        var envKey = defaults.EffectiveApiKey(activeKind, isTts);
        if (!string.IsNullOrWhiteSpace(envKey))
            return (true, ProviderDirectory.Last4(envKey));

        return (false, null);
    }

    private async Task<(VoiceProviderTarget? Target, string? Error)> ResolveTargetAsync(
        string kind,
        string? providerName,
        string? baseUrl,
        string? protectedKey,
        bool isTts,
        CancellationToken ct)
    {
        switch (kind)
        {
            case VoiceProviderKinds.Browser:
                return (null, "Speech-to-text is set to browser dictation; choose a server STT provider for API and channel voice notes.");
            case VoiceProviderKinds.Provider:
            {
                var target = await ResolveDirectoryProviderAsync(providerName, ct);
                return target is null
                    ? (null, $"Configured {(isTts ? "text-to-speech" : "speech-to-text")} provider is unavailable.")
                    : (target, null);
            }
            case VoiceProviderKinds.OpenAiCustom:
            {
                var url = TrimOrNull(baseUrl);
                if (url is null)
                    return (null, "Custom OpenAI-compatible base URL is not configured.");

                var (keyOk, key) = UnprotectOrFallback(protectedKey, VoiceProviderKinds.OpenAiCustom, isTts);
                if (!keyOk)
                    return (null, "Stored voice API key could not be decrypted.");

                return (new VoiceProviderTarget(url, key, VoiceProviderKinds.OpenAiCustom), null);
            }
            case VoiceProviderKinds.ElevenLabs:
            {
                var url = TrimOrNull(baseUrl) ?? VoiceSettings.DefaultElevenLabsBaseUrl;
                var (keyOk, key) = UnprotectOrFallback(protectedKey, VoiceProviderKinds.ElevenLabs, isTts);
                if (!keyOk)
                    return (null, "Stored ElevenLabs API key could not be decrypted.");
                if (string.IsNullOrWhiteSpace(key))
                    return (null, "ElevenLabs API key is not configured.");

                return (new VoiceProviderTarget(url, key, VoiceProviderKinds.ElevenLabs), null);
            }
            case VoiceProviderKinds.Edge:
            {
                if (!isTts)
                    return (null, "Edge TTS does not support speech-to-text.");

                return (new VoiceProviderTarget(TrimOrNull(baseUrl) ?? "", null, VoiceProviderKinds.Edge), null);
            }
            default:
                return (null, $"Unsupported voice provider kind '{kind}'.");
        }
    }

    private (bool Ok, string? Key) UnprotectOrFallback(string? protectedKey, string kind, bool isTts)
    {
        if (!string.IsNullOrEmpty(protectedKey))
        {
            if (protector.TryUnprotect(protectedKey, out var plain) && !string.IsNullOrEmpty(plain))
                return (true, plain);
            return (false, null);
        }

        return (true, defaults.EffectiveApiKey(kind, isTts));
    }

    private async Task<VoiceProviderTarget?> ResolveDirectoryProviderAsync(string? providerName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            return null;

        var resolved = await providers.FindAsync(providerName.Trim(), ct);
        if (resolved is not { Kind: ProviderKinds.OpenAiCompatible, KeyUnreadable: false, BaseUrl: { Length: > 0 } baseUrl })
            return null;

        return new VoiceProviderTarget(baseUrl, resolved.ApiKey, VoiceProviderKinds.Provider, ProviderSlug: resolved.Name, ResolvedKind: resolved.Kind);
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static byte[] CreateSilentWavBytes()
    {
        // 0.5 seconds of 16kHz, 16-bit mono PCM silence (16,000 bytes + 44-byte RIFF header)
        const int sampleRate = 16000;
        const int dataBytes = sampleRate; // 0.5s * 16000 * 2 bytes
        var wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), sampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), sampleRate * 2);
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (short)2);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (short)16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), dataBytes);
        return wav;
    }
}
