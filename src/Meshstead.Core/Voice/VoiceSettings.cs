namespace Meshstead.Voice;

public static class VoiceProviderKinds
{
    public const string Browser = "browser";
    public const string Provider = "provider";
    public const string OpenAiCustom = "openai-custom";
    public const string ElevenLabs = "elevenlabs";
    public const string Edge = "edge";

    public static string Normalize(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? Provider : kind.Trim().ToLowerInvariant();

    public static bool IsValidStt(string kind) =>
        kind is Browser or Provider or OpenAiCustom or ElevenLabs;

    public static bool IsValidTts(string kind) =>
        kind is Provider or OpenAiCustom or ElevenLabs or Edge;
}

/// <summary>
/// Per-org voice (STT &amp; TTS) configuration, one document per org with <see cref="Id"/> equal to <see cref="IdFor"/>.
/// Stored providers are referenced by name from <c>ProviderDirectory</c>, or configured directly via <c>SttKind</c>/<c>TtsKind</c>.
/// </summary>
public sealed class VoiceSettings
{
    public const long DefaultMaxAudioBytes = 25L * 1024 * 1024;
    public const long MinMaxAudioBytes = 1024;
    public const long MaxAllowedAudioBytes = 100L * 1024 * 1024;
    public const int MaxTranscriptionResponseBytes = 4 * 1024 * 1024;
    public const int MaxTtsInputLength = 4096;
    public const string DefaultSttModel = "whisper-1";
    public const string DefaultTtsModel = "tts-1";
    public const string DefaultTtsVoice = "alloy";

    public const string DefaultElevenLabsBaseUrl = "https://api.elevenlabs.io/v1";
    public const string DefaultElevenLabsSttModel = "scribe_v1";
    public const string DefaultElevenLabsTtsModel = "eleven_turbo_v2_5";
    public const string DefaultElevenLabsTtsVoice = "21m00Tcm4TlvDq8ikWAM";
    public const string DefaultEdgeTtsVoice = "en-US-AriaNeural";

    public static readonly IReadOnlySet<string> SupportedSpeechFormats =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mp3", "opus", "aac", "flac", "wav", "pcm" };

    public static string IdFor(Guid orgId) => orgId.ToString("D");

    public static string DefaultSttModelFor(string kind) =>
        VoiceProviderKinds.Normalize(kind) switch
        {
            VoiceProviderKinds.Browser => "",
            VoiceProviderKinds.ElevenLabs => DefaultElevenLabsSttModel,
            _ => DefaultSttModel,
        };

    public static string DefaultTtsModelFor(string kind) =>
        VoiceProviderKinds.Normalize(kind) switch
        {
            VoiceProviderKinds.ElevenLabs => DefaultElevenLabsTtsModel,
            VoiceProviderKinds.Edge => "",
            _ => DefaultTtsModel,
        };

    public static string DefaultTtsVoiceFor(string kind) =>
        VoiceProviderKinds.Normalize(kind) switch
        {
            VoiceProviderKinds.ElevenLabs => DefaultElevenLabsTtsVoice,
            VoiceProviderKinds.Edge => DefaultEdgeTtsVoice,
            _ => DefaultTtsVoice,
        };

    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }

    public bool SttEnabled { get; set; }
    public string? SttKind { get; set; }
    public string? SttProvider { get; set; }
    public string? SttBaseUrl { get; set; }
    public string? SttProtectedKey { get; set; }
    public string? SttKeyLast4 { get; set; }
    public string? SttModel { get; set; }

    public bool TtsEnabled { get; set; }
    public string? TtsKind { get; set; }
    public string? TtsProvider { get; set; }
    public string? TtsBaseUrl { get; set; }
    public string? TtsProtectedKey { get; set; }
    public string? TtsKeyLast4 { get; set; }
    public string? TtsModel { get; set; }
    public string? TtsVoice { get; set; }

    public long MaxAudioBytes { get; set; } = DefaultMaxAudioBytes;

    public DateTimeOffset UpdatedAt { get; set; }
    public Guid UpdatedBy { get; set; }
}
