using Marten;
using Meshstead.Orgs;
using Meshstead.Voice;
using Wolverine.Http;

namespace Meshstead.Web.Voice;

public sealed record VoiceStatusView(
    bool SttEnabled,
    bool TtsEnabled,
    long MaxAudioBytes,
    string SttKind = VoiceProviderKinds.Provider);

public static class GetVoiceStatusEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    [WolverineGet("/api/voice/status")]
    public static VoiceStatusView Get([NotBody] VoiceSettings? settings, VoiceService voice)
    {
        var effective = voice.GetEffectiveSettings(settings);
        return new(
            effective?.SttEnabled ?? false,
            effective?.TtsEnabled ?? false,
            effective is { MaxAudioBytes: > 0 } ? effective.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes,
            effective is not null ? VoiceProviderKinds.Normalize(effective.SttKind) : VoiceProviderKinds.Browser);
    }
}
