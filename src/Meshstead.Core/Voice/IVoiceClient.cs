namespace Meshstead.Voice;

public sealed record VoiceProviderTarget(
    string BaseUrl,
    string? ApiKey,
    string Kind = VoiceProviderKinds.Provider,
    string? ProviderSlug = null,
    string? ResolvedKind = null)
{
    public override string ToString() => $"{nameof(VoiceProviderTarget)} {{ Kind = {Kind}, BaseUrl = {BaseUrl} }}";
}

public sealed record VoiceTranscriptionRequest(
    VoiceProviderTarget Target,
    Stream AudioStream,
    string FileName,
    string ContentType,
    string Model,
    string? Language = null,
    string? Prompt = null,
    string? ResponseFormat = null);

public sealed record VoiceTranscriptionResult(
    string Text,
    string? RawBody = null,
    string? ContentType = null);

public sealed record VoiceSpeechRequest(
    VoiceProviderTarget Target,
    string Input,
    string Model,
    string Voice,
    string ResponseFormat = "mp3",
    double? Speed = null,
    long MaxAudioBytes = VoiceSettings.DefaultMaxAudioBytes);

public sealed record VoiceSpeechResult(byte[] Audio, string ContentType);

public sealed class VoiceClientException(string message, int? statusCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public int? StatusCode { get; } = statusCode;
}

/// <summary>
/// Provider-agnostic client for speech-to-text transcription and text-to-speech synthesis.
/// </summary>
public interface IVoiceClient
{
    Task<VoiceTranscriptionResult> TranscribeAsync(VoiceTranscriptionRequest request, CancellationToken ct);
    Task<VoiceSpeechResult> SpeakAsync(VoiceSpeechRequest request, CancellationToken ct);
}
