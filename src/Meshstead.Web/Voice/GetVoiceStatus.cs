using Marten;
using Meshstead.Orgs;
using Meshstead.Voice;
using Wolverine.Http;

namespace Meshstead.Web.Voice;

public sealed record VoiceStatusView(bool SttEnabled, bool TtsEnabled, long MaxAudioBytes);

public static class GetVoiceStatusEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    [WolverineGet("/api/voice/status")]
    public static VoiceStatusView Get([NotBody] VoiceSettings? settings) =>
        new(
            settings?.SttEnabled ?? false,
            settings?.TtsEnabled ?? false,
            settings is { MaxAudioBytes: > 0 } ? settings.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes);
}
