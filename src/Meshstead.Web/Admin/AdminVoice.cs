using Marten;
using Meshstead.Orgs;
using Meshstead.Voice;
using Meshstead.Web.Auth;
using Meshstead.Web.Voice;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record VoiceAdminView(
    bool SttEnabled,
    string SttKind,
    string? SttProvider,
    string? SttBaseUrl,
    bool SttKeySet,
    string? SttKeyLast4,
    string? SttModel,
    bool TtsEnabled,
    string TtsKind,
    string? TtsProvider,
    string? TtsBaseUrl,
    bool TtsKeySet,
    string? TtsKeyLast4,
    string? TtsModel,
    string? TtsVoice,
    long MaxAudioBytes,
    bool UsingEnvDefaults,
    DateTimeOffset? UpdatedAt);

public static class AdminVoiceEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/voice")]
    public static VoiceAdminView Get([NotBody] VoiceSettings? settings, VoiceService voice) =>
        voice.ToAdminView(settings);
}
