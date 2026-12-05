using Marten;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Voice;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PutVoice(
    bool SttEnabled,
    string? SttProvider,
    string? SttModel,
    bool TtsEnabled,
    string? TtsProvider,
    string? TtsModel,
    string? TtsVoice,
    long? MaxAudioBytes);

public static class PutVoiceEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    public static async Task<ProblemDetails> ValidateAsync(
        PutVoice cmd,
        ProviderDirectory providers,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("Voice settings payload is required.");

        if (cmd.SttEnabled)
        {
            var problem = await ValidateProviderAsync(cmd.SttProvider, "speech-to-text", providers, ct);
            if (problem is not null) return problem;
        }

        if (cmd.TtsEnabled)
        {
            var problem = await ValidateProviderAsync(cmd.TtsProvider, "text-to-speech", providers, ct);
            if (problem is not null) return problem;
        }

        if (cmd.MaxAudioBytes is { } maxBytes
            && (maxBytes < VoiceSettings.MinMaxAudioBytes || maxBytes > VoiceSettings.MaxAllowedAudioBytes))
        {
            return Refusals.BadRequest(
                $"MaxAudioBytes must be between {VoiceSettings.MinMaxAudioBytes} and {VoiceSettings.MaxAllowedAudioBytes}.");
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/voice"), EmptyResponse]
    public static IStorageAction<VoiceSettings> Put(
        PutVoice cmd,
        [NotBody] VoiceSettings? existing,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var setting = existing ?? new VoiceSettings
        {
            Id = VoiceSettings.IdFor(caller.OrgId),
            OrgId = caller.OrgId,
        };

        setting.OrgId = caller.OrgId;
        setting.SttEnabled = cmd.SttEnabled;
        setting.SttProvider = TrimOrNull(cmd.SttProvider);
        setting.SttModel = TrimOrNull(cmd.SttModel) ?? VoiceSettings.DefaultSttModel;

        setting.TtsEnabled = cmd.TtsEnabled;
        setting.TtsProvider = TrimOrNull(cmd.TtsProvider);
        setting.TtsModel = TrimOrNull(cmd.TtsModel) ?? VoiceSettings.DefaultTtsModel;
        setting.TtsVoice = TrimOrNull(cmd.TtsVoice) ?? VoiceSettings.DefaultTtsVoice;

        setting.MaxAudioBytes = cmd.MaxAudioBytes ?? (existing?.MaxAudioBytes > 0 ? existing.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes);
        setting.UpdatedAt = clock.GetUtcNow();
        setting.UpdatedBy = caller.Id;

        return Storage.Store(setting);
    }

    private static async Task<ProblemDetails?> ValidateProviderAsync(
        string? providerName,
        string capability,
        ProviderDirectory providers,
        CancellationToken ct)
    {
        var trimmed = TrimOrNull(providerName);
        if (trimmed is null)
            return Refusals.BadRequest($"Select an OpenAI-compatible provider for {capability}.");

        var resolved = await providers.FindAsync(trimmed, ct);
        if (resolved is null)
            return Refusals.BadRequest($"Provider '{trimmed}' was not found.");

        if (!string.Equals(resolved.Kind, ProviderKinds.OpenAiCompatible, StringComparison.Ordinal))
            return Refusals.BadRequest($"Provider '{trimmed}' must be an OpenAI-compatible provider for {capability}.");

        if (string.IsNullOrWhiteSpace(resolved.BaseUrl))
            return Refusals.BadRequest($"Provider '{trimmed}' does not have a base URL configured.");

        if (resolved.KeyUnreadable)
            return Refusals.BadRequest(ProviderDirectory.UnreadableKey(trimmed));

        return null;
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
