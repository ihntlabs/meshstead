using Marten;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Voice;
using Meshstead.Web.Auth;
using Meshstead.Web.Voice;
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
    long? MaxAudioBytes,
    string? SttKind = null,
    string? SttBaseUrl = null,
    string? SttApiKey = null,
    string? TtsKind = null,
    string? TtsBaseUrl = null,
    string? TtsApiKey = null)
{
    /// <summary>Leaves API keys out so the record never prints secrets.</summary>
    public override string ToString() =>
        $"{nameof(PutVoice)} {{ SttEnabled = {SttEnabled}, SttKind = {SttKind}, SttProvider = {SttProvider}, TtsEnabled = {TtsEnabled}, TtsKind = {TtsKind}, TtsProvider = {TtsProvider} }}";
}

public static class PutVoiceEndpoint
{
    public static readonly string ShortKey = $"A voice API key must be at least {SecretForms.MinLength} characters.";
    public const string KeyCharacters = "A voice API key may hold only letters, digits, and symbols, with no spaces.";
    public const string BadAddress = "A voice provider base URL must be a full http or https address with no credentials, query, or fragment.";

    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    public static async Task<ProblemDetails> ValidateAsync(
        PutVoice cmd,
        [NotBody] VoiceSettings? existing,
        ProviderDirectory providers,
        VoiceService voice,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("Voice settings payload is required.");

        var sttKind = VoiceProviderKinds.Normalize(cmd.SttKind);
        if (!VoiceProviderKinds.IsValidStt(sttKind))
            return Refusals.BadRequest($"Unsupported speech-to-text provider kind '{sttKind}'.");

        var ttsKind = VoiceProviderKinds.Normalize(cmd.TtsKind);
        if (!VoiceProviderKinds.IsValidTts(ttsKind))
            return Refusals.BadRequest($"Unsupported text-to-speech provider kind '{ttsKind}'.");

        if (cmd.SttEnabled)
        {
            var problem = await ValidateCapabilityAsync(
                sttKind, cmd.SttProvider, cmd.SttBaseUrl, cmd.SttApiKey,
                isTts: false, "speech-to-text", existing, providers, voice, ct);
            if (problem is not null) return problem;
        }

        if (cmd.TtsEnabled)
        {
            var problem = await ValidateCapabilityAsync(
                ttsKind, cmd.TtsProvider, cmd.TtsBaseUrl, cmd.TtsApiKey,
                isTts: true, "text-to-speech", existing, providers, voice, ct);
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
        ISecretProtector protector,
        TimeProvider clock)
    {
        var setting = existing ?? new VoiceSettings
        {
            Id = VoiceSettings.IdFor(caller.OrgId),
            OrgId = caller.OrgId,
        };

        var sttKind = VoiceProviderKinds.Normalize(cmd.SttKind);
        var ttsKind = VoiceProviderKinds.Normalize(cmd.TtsKind);

        setting.OrgId = caller.OrgId;
        setting.SttEnabled = cmd.SttEnabled;
        setting.SttKind = sttKind;
        setting.SttProvider = sttKind == VoiceProviderKinds.Provider ? TrimOrNull(cmd.SttProvider) : null;
        setting.SttBaseUrl = sttKind is VoiceProviderKinds.OpenAiCustom or VoiceProviderKinds.ElevenLabs
            ? TrimOrNull(cmd.SttBaseUrl)
            : null;
        setting.SttModel = TrimOrNull(cmd.SttModel) ?? VoiceSettings.DefaultSttModelFor(sttKind);
        UpdateKey(
            sttKind,
            TrimOrNull(cmd.SttApiKey),
            VoiceProviderKinds.Normalize(existing?.SttKind),
            existing?.SttProtectedKey,
            existing?.SttKeyLast4,
            protector,
            (pk, l4) => { setting.SttProtectedKey = pk; setting.SttKeyLast4 = l4; });

        setting.TtsEnabled = cmd.TtsEnabled;
        setting.TtsKind = ttsKind;
        setting.TtsProvider = ttsKind == VoiceProviderKinds.Provider ? TrimOrNull(cmd.TtsProvider) : null;
        setting.TtsBaseUrl = ttsKind is VoiceProviderKinds.OpenAiCustom or VoiceProviderKinds.ElevenLabs
            ? TrimOrNull(cmd.TtsBaseUrl)
            : null;
        setting.TtsModel = TrimOrNull(cmd.TtsModel) ?? VoiceSettings.DefaultTtsModelFor(ttsKind);
        setting.TtsVoice = TrimOrNull(cmd.TtsVoice) ?? VoiceSettings.DefaultTtsVoiceFor(ttsKind);
        UpdateKey(
            ttsKind,
            TrimOrNull(cmd.TtsApiKey),
            VoiceProviderKinds.Normalize(existing?.TtsKind),
            existing?.TtsProtectedKey,
            existing?.TtsKeyLast4,
            protector,
            (pk, l4) => { setting.TtsProtectedKey = pk; setting.TtsKeyLast4 = l4; });

        setting.MaxAudioBytes = cmd.MaxAudioBytes ?? (existing?.MaxAudioBytes > 0 ? existing.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes);
        setting.UpdatedAt = clock.GetUtcNow();
        setting.UpdatedBy = caller.Id;

        return Storage.Store(setting);
    }

    private static void UpdateKey(
        string kind,
        string? suppliedKey,
        string existingKind,
        string? existingProtectedKey,
        string? existingLast4,
        ISecretProtector protector,
        Action<string?, string?> assign)
    {
        if (kind is not (VoiceProviderKinds.OpenAiCustom or VoiceProviderKinds.ElevenLabs))
        {
            assign(null, null);
            return;
        }

        if (suppliedKey is not null)
        {
            assign(protector.Protect(suppliedKey), ProviderDirectory.Last4(suppliedKey));
            return;
        }

        if (existingKind == kind && !string.IsNullOrEmpty(existingProtectedKey))
        {
            assign(existingProtectedKey, existingLast4);
            return;
        }

        assign(null, null);
    }

    private static async Task<ProblemDetails?> ValidateCapabilityAsync(
        string kind,
        string? providerName,
        string? baseUrl,
        string? apiKey,
        bool isTts,
        string capability,
        VoiceSettings? existing,
        ProviderDirectory providers,
        VoiceService voice,
        CancellationToken ct)
    {
        switch (kind)
        {
            case VoiceProviderKinds.Provider:
                return await ValidateProviderAsync(providerName, capability, providers, ct);

            case VoiceProviderKinds.OpenAiCustom:
                if (!ValidServerAddress(baseUrl))
                    return Refusals.BadRequest(BadAddress);
                return ValidateOptionalKey(apiKey);

            case VoiceProviderKinds.ElevenLabs:
                if (!string.IsNullOrWhiteSpace(baseUrl) && !ValidServerAddress(baseUrl))
                    return Refusals.BadRequest(BadAddress);
                var keyProblem = ValidateOptionalKey(apiKey);
                if (keyProblem is not null)
                    return keyProblem;
                if (TrimOrNull(apiKey) is null && !voice.HasEffectiveKey(existing, VoiceProviderKinds.ElevenLabs, isTts))
                    return Refusals.BadRequest($"ElevenLabs requires an API key for {capability}.");
                return null;

            case VoiceProviderKinds.Browser:
            case VoiceProviderKinds.Edge:
                return null;

            default:
                return Refusals.BadRequest($"Unsupported provider kind '{kind}'.");
        }
    }

    private static ProblemDetails? ValidateOptionalKey(string? apiKey)
    {
        var trimmed = TrimOrNull(apiKey);
        if (trimmed is null)
            return null;
        if (trimmed.Length < SecretForms.MinLength)
            return Refusals.BadRequest(ShortKey);
        if (!trimmed.All(c => c is > ' ' and < '\u007f'))
            return Refusals.BadRequest(KeyCharacters);
        return null;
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

    private static bool ValidServerAddress(string? url) =>
        url is not null
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && url.IndexOfAny(['@', '?', '#']) < 0
        && string.IsNullOrEmpty(uri.UserInfo);

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
