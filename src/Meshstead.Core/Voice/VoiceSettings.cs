namespace Meshstead.Voice;

/// <summary>
/// Per-org voice (STT &amp; TTS) configuration, one document per org with <see cref="Id"/> equal to <see cref="IdFor"/>.
/// Stored providers are referenced by name from <c>ProviderDirectory</c>.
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

    public static readonly IReadOnlySet<string> SupportedSpeechFormats =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mp3", "opus", "aac", "flac", "wav", "pcm" };

    public static string IdFor(Guid orgId) => orgId.ToString("D");

    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }

    public bool SttEnabled { get; set; }
    public string? SttProvider { get; set; }
    public string? SttModel { get; set; }

    public bool TtsEnabled { get; set; }
    public string? TtsProvider { get; set; }
    public string? TtsModel { get; set; }
    public string? TtsVoice { get; set; }

    public long MaxAudioBytes { get; set; } = DefaultMaxAudioBytes;

    public DateTimeOffset UpdatedAt { get; set; }
    public Guid UpdatedBy { get; set; }
}
