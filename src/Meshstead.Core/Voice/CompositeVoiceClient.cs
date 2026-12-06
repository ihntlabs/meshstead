namespace Meshstead.Voice;

/// <summary>
/// Routes <see cref="IVoiceClient"/> operations to the provider implementation matching <see cref="VoiceProviderTarget.Kind"/>.
/// </summary>
public sealed class CompositeVoiceClient(
    OpenAiVoiceClient openAi,
    ElevenLabsVoiceClient elevenLabs,
    EdgeTtsClient edge) : IVoiceClient
{
    public Task<VoiceTranscriptionResult> TranscribeAsync(VoiceTranscriptionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return VoiceProviderKinds.Normalize(request.Target.Kind) switch
        {
            VoiceProviderKinds.ElevenLabs => elevenLabs.TranscribeAsync(request, ct),
            VoiceProviderKinds.Edge => edge.TranscribeAsync(request, ct),
            _ => openAi.TranscribeAsync(request, ct),
        };
    }

    public Task<VoiceSpeechResult> SpeakAsync(VoiceSpeechRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return VoiceProviderKinds.Normalize(request.Target.Kind) switch
        {
            VoiceProviderKinds.ElevenLabs => elevenLabs.SpeakAsync(request, ct),
            VoiceProviderKinds.Edge => edge.SpeakAsync(request, ct),
            _ => openAi.SpeakAsync(request, ct),
        };
    }
}
