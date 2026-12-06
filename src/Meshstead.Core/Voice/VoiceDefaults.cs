using Microsoft.Extensions.Configuration;

namespace Meshstead.Voice;

/// <summary>
/// Optional server-side defaults for Voice (STT &amp; TTS) read from <c>Meshstead:Voice:*</c>.
/// Used when no org-level <see cref="VoiceSettings"/> document exists, or as a fallback API key when kinds match.
/// </summary>
public sealed record VoiceDefaults(
    bool SttEnabled,
    string? SttKind,
    string? SttProvider,
    string? SttBaseUrl,
    string? SttApiKey,
    string? SttModel,
    bool TtsEnabled,
    string? TtsKind,
    string? TtsProvider,
    string? TtsBaseUrl,
    string? TtsApiKey,
    string? TtsModel,
    string? TtsVoice,
    string? ElevenLabsApiKey,
    long? MaxAudioBytes)
{
    public static readonly VoiceDefaults Empty = new(
        false, null, null, null, null, null,
        false, null, null, null, null, null, null,
        null, null);

    public bool HasAnyConfig => SttEnabled || TtsEnabled;

    public override string ToString() =>
        $"{nameof(VoiceDefaults)} {{ SttEnabled = {SttEnabled}, SttKind = {SttKind}, TtsEnabled = {TtsEnabled}, TtsKind = {TtsKind} }}";

    public string? EffectiveApiKey(string kind, bool isTts)
    {
        var normalized = VoiceProviderKinds.Normalize(kind);
        var primary = TrimOrNull(isTts ? TtsApiKey : SttApiKey);
        if (primary is not null)
            return primary;
        return normalized == VoiceProviderKinds.ElevenLabs ? TrimOrNull(ElevenLabsApiKey) : null;
    }

    public IEnumerable<string> AllApiKeys()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in new[] { SttApiKey, TtsApiKey, ElevenLabsApiKey })
        {
            var trimmed = TrimOrNull(raw);
            if (trimmed is not null && seen.Add(trimmed))
                yield return trimmed;
        }
    }

    public static VoiceDefaults Read(IConfiguration config)
    {
        var s = config.GetSection("Meshstead:Voice");
        if (!s.Exists())
            return Empty;

        return new VoiceDefaults(
            SttEnabled: s.GetValue("SttEnabled", false),
            SttKind: TrimOrNull(s["SttKind"]),
            SttProvider: TrimOrNull(s["SttProvider"]),
            SttBaseUrl: TrimOrNull(s["SttBaseUrl"]),
            SttApiKey: TrimOrNull(s["SttApiKey"]),
            SttModel: TrimOrNull(s["SttModel"]),
            TtsEnabled: s.GetValue("TtsEnabled", false),
            TtsKind: TrimOrNull(s["TtsKind"]),
            TtsProvider: TrimOrNull(s["TtsProvider"]),
            TtsBaseUrl: TrimOrNull(s["TtsBaseUrl"]),
            TtsApiKey: TrimOrNull(s["TtsApiKey"]),
            TtsModel: TrimOrNull(s["TtsModel"]),
            TtsVoice: TrimOrNull(s["TtsVoice"]),
            ElevenLabsApiKey: TrimOrNull(s["ElevenLabsApiKey"]),
            MaxAudioBytes: s.GetValue<long?>("MaxAudioBytes"));
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
