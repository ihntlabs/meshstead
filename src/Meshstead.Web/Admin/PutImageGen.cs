using Marten;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PutImageGen(
    string Kind,
    string? Provider,
    string? Url,
    string? ApiKey,
    string? Model,
    string? DefaultSize,
    string? DefaultQuality)
{
    /// <summary>Leaves the key out, so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(PutImageGen)} {{ Kind = {Kind}, Provider = {Provider}, Url = {Url}, Model = {Model}, DefaultSize = {DefaultSize}, DefaultQuality = {DefaultQuality} }}";
}

public static class PutImageGenEndpoint
{
    public const string KindRefused = "Choose Model provider, OpenAI, Google Gemini, Custom OpenAI-compatible, or off.";
    public const string NoKey = "An API key is required for this service.";
    public static readonly string ShortKey = $"A key must be at least {SecretForms.MinLength} characters.";
    public const string KeyCharacters = "A key holds only letters, digits and symbols, with no spaces.";
    public const string BadAddress = "A custom image endpoint URL must be a full http or https address, with no name, password, query or fragment.";
    public const string BadModel = "Model must be 128 characters or fewer and contain no spaces or control characters.";
    public const string BadGeminiModel = "Gemini model identifiers cannot contain '/', '?', '#', or '..'.";
    public const string BadSize = "Default size must be auto, 1024x1024, 1536x1024, or 1024x1536.";
    public const string BadQuality = "Default quality must be auto, low, medium, or high.";

    public static Task<ImageGenSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ImageGenSetting>(caller.OrgId, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        PutImageGen? cmd,
        [NotBody] ImageGenSetting? existing,
        ProviderDirectory providers,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("Image generation settings payload is required.");

        if (cmd.Kind == ImageGenView.Off)
            return WolverineContinue.NoProblems;

        if (!ImageGenSetting.IsValidKind(cmd.Kind))
            return Refusals.BadRequest(KindRefused);

        var model = TrimOrNull(cmd.Model);
        if (model is not null)
        {
            if (model.Length > 128 || model.Any(c => c <= ' ' || c >= '\u007f'))
                return Refusals.BadRequest(BadModel);
            if (cmd.Kind == ImageGenSetting.Gemini
                && (model.Contains('/') || model.Contains('?') || model.Contains('#') || model.Contains("..", StringComparison.Ordinal)))
            {
                return Refusals.BadRequest(BadGeminiModel);
            }
        }

        var size = TrimOrNull(cmd.DefaultSize);
        if (size is not null && !ImageGenSetting.SupportedSizes.Contains(size))
            return Refusals.BadRequest(BadSize);

        var quality = TrimOrNull(cmd.DefaultQuality);
        if (quality is not null && !ImageGenSetting.SupportedQualities.Contains(quality))
            return Refusals.BadRequest(BadQuality);

        switch (cmd.Kind)
        {
            case ImageGenSetting.Provider:
            {
                var providerName = TrimOrNull(cmd.Provider);
                if (providerName is null)
                    return Refusals.BadRequest("Select an OpenAI-compatible model provider.");
                var resolved = await providers.FindAsync(providerName, ct);
                if (resolved is null)
                    return Refusals.BadRequest($"Provider '{providerName}' was not found.");
                if (!string.Equals(resolved.Kind, ProviderKinds.OpenAiCompatible, StringComparison.Ordinal))
                    return Refusals.BadRequest($"Provider '{providerName}' must be an OpenAI-compatible provider.");
                if (string.IsNullOrWhiteSpace(resolved.BaseUrl))
                    return Refusals.BadRequest($"Provider '{providerName}' does not have a base URL configured.");
                if (resolved.KeyUnreadable)
                    return Refusals.BadRequest(ProviderDirectory.UnreadableKey(providerName));
                return WolverineContinue.NoProblems;
            }

            case ImageGenSetting.OpenAi:
            case ImageGenSetting.Gemini:
            {
                var key = TrimOrNull(cmd.ApiKey);
                if (key is null && !HasKeyForKind(existing, cmd.Kind))
                    return Refusals.BadRequest(NoKey);
                return ValidateOptionalKey(key) ?? WolverineContinue.NoProblems;
            }

            case ImageGenSetting.OpenAiCustom:
                if (!ValidServerAddress(cmd.Url))
                    return Refusals.BadRequest(BadAddress);
                return ValidateOptionalKey(TrimOrNull(cmd.ApiKey)) ?? WolverineContinue.NoProblems;

            default:
                return Refusals.BadRequest(KindRefused);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/image-gen"), EmptyResponse]
    public static IStorageAction<ImageGenSetting> Put(
        PutImageGen cmd,
        [NotBody] ImageGenSetting? existing,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        if (cmd.Kind == ImageGenView.Off)
            return existing is null ? Storage.Nothing<ImageGenSetting>() : Storage.Delete(existing);

        var setting = existing ?? new ImageGenSetting { Id = caller.OrgId };
        var previousKind = existing?.Kind;

        setting.Kind = cmd.Kind;
        setting.ProviderName = cmd.Kind == ImageGenSetting.Provider ? TrimOrNull(cmd.Provider) : null;
        setting.Url = cmd.Kind == ImageGenSetting.OpenAiCustom ? TrimOrNull(cmd.Url) : null;
        setting.Model = TrimOrNull(cmd.Model) ?? ImageGenSetting.DefaultModelFor(cmd.Kind);
        setting.DefaultSize = TrimOrNull(cmd.DefaultSize)?.ToLowerInvariant() ?? ImageGenSetting.DefaultSizeValue;
        setting.DefaultQuality = TrimOrNull(cmd.DefaultQuality)?.ToLowerInvariant() ?? ImageGenSetting.DefaultQualityValue;

        if (cmd.Kind == ImageGenSetting.Provider)
        {
            setting.ProtectedKey = null;
            setting.KeyLast4 = null;
        }
        else if (TrimOrNull(cmd.ApiKey) is { } key)
        {
            setting.ProtectedKey = protector.Protect(key);
            setting.KeyLast4 = ProviderDirectory.Last4(key);
        }
        else if (previousKind != cmd.Kind)
        {
            setting.ProtectedKey = null;
            setting.KeyLast4 = null;
        }

        setting.UpdatedAt = clock.GetUtcNow();
        setting.UpdatedBy = caller.Id;
        return Storage.Store(setting);
    }

    private static ProblemDetails? ValidateOptionalKey(string? key)
    {
        if (key is null)
            return null;
        if (key.Length < SecretForms.MinLength)
            return Refusals.BadRequest(ShortKey);
        if (!key.All(c => c is > ' ' and < '\u007f'))
            return Refusals.BadRequest(KeyCharacters);
        return null;
    }

    private static bool HasKeyForKind(ImageGenSetting? existing, string kind) =>
        existing is not null
        && string.Equals(existing.Kind, kind, StringComparison.Ordinal)
        && !string.IsNullOrEmpty(existing.ProtectedKey);

    private static bool ValidServerAddress(string? url) =>
        url is not null
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && url.IndexOfAny(['@', '?', '#']) < 0
        && string.IsNullOrEmpty(uri.UserInfo);

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
