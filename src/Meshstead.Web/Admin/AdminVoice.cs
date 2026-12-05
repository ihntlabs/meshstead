using Marten;
using Meshstead.Orgs;
using Meshstead.Voice;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record VoiceAdminView(
    bool SttEnabled,
    string? SttProvider,
    string? SttModel,
    bool TtsEnabled,
    string? TtsProvider,
    string? TtsModel,
    string? TtsVoice,
    long MaxAudioBytes,
    DateTimeOffset? UpdatedAt);

public static class AdminVoiceEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/voice")]
    public static VoiceAdminView Get([NotBody] VoiceSettings? settings) =>
        settings is null
            ? new VoiceAdminView(
                false,
                null,
                VoiceSettings.DefaultSttModel,
                false,
                null,
                VoiceSettings.DefaultTtsModel,
                VoiceSettings.DefaultTtsVoice,
                VoiceSettings.DefaultMaxAudioBytes,
                null)
            : new VoiceAdminView(
                settings.SttEnabled,
                settings.SttProvider,
                settings.SttModel,
                settings.TtsEnabled,
                settings.TtsProvider,
                settings.TtsModel,
                settings.TtsVoice,
                settings.MaxAudioBytes > 0 ? settings.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes,
                settings.UpdatedAt);
}
