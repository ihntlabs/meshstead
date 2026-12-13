using Marten;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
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
    string? DefaultQuality,
    bool ClearKey = false)
{
    /// <summary>Leaves the key out, so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(PutImageGen)} {{ Kind = {Kind}, Provider = {Provider}, Url = {Url}, Model = {Model}, DefaultSize = {DefaultSize}, DefaultQuality = {DefaultQuality}, ClearKey = {ClearKey} }}";
}

public sealed record PutImageGenData(ImageGenSetting? Existing, bool ChatGptAvailable);

public static class PutImageGenEndpoint
{
    public const string KindRefused = "Choose ChatGPT account, Model provider, OpenAI, Google Gemini, Custom OpenAI-compatible, or off.";
    public const string NoKey = "An API key is required for this service.";
    public static readonly string ShortKey = $"A key must be at least {SecretForms.MinLength} characters.";
    public const string KeyCharacters = "A key holds only letters, digits and symbols, with no spaces.";
    public const string BadAddress = "A custom image endpoint URL must be a full http or https address, with no name, password, query or fragment.";
    public const string StoredKeyUrlMismatch = "Cannot reuse a stored image generation API key when the endpoint URL has changed. Re-enter the API key or clear it for a keyless local endpoint.";
    public const string BadModel = "Model must be 128 characters or fewer and contain no spaces or control characters.";
    public const string BadGeminiModel = "Gemini model identifiers cannot contain '/', '?', '#', or '..'.";
    public const string BadSize = "Default size must be auto, 1024x1024, 1536x1024, or 1024x1536.";
    public const string BadQuality = "Default quality must be auto, low, medium, or high.";

    public static async Task<PutImageGenData> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        IChatGptImageGenAccess chatGptAccess,
        CancellationToken ct)
    {
        var existing = await session.LoadAsync<ImageGenSetting>(caller.OrgId, ct);
        var chatGptAvailable = await chatGptAccess.IsAvailableAsync(caller.OrgId, ct);
        return new PutImageGenData(existing, chatGptAvailable);
    }

    public static async Task<ProblemDetails> ValidateAsync(
        PutImageGen? cmd,
        [NotBody] PutImageGenData data,
        ProviderDirectory providers,
        IHostResolver resolver,
        GuardFloor floor,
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
                if (key is null && (cmd.ClearKey || !HasKeyForKind(data.Existing, cmd.Kind)))
                    return Refusals.BadRequest(NoKey);
                return ValidateOptionalKey(key) ?? WolverineContinue.NoProblems;
            }

            case ImageGenSetting.OpenAiCustom:
            {
                if (!ValidServerAddress(cmd.Url))
                    return Refusals.BadRequest(BadAddress);
                var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(cmd.Url, resolver, floor, allowQuery: false, ct);
                if (urlErr is not null)
                    return Refusals.BadRequest(urlErr);
                var key = TrimOrNull(cmd.ApiKey);
                if (key is null && !cmd.ClearKey && HasKeyForKind(data.Existing, ImageGenSetting.OpenAiCustom))
                {
                    var oldUrl = ProviderPresets.NormalizeUrlForCompare(data.Existing!.Url);
                    var newUrl = ProviderPresets.NormalizeUrlForCompare(cmd.Url);
                    if (!string.Equals(oldUrl, newUrl, StringComparison.Ordinal))
                        return Refusals.BadRequest(StoredKeyUrlMismatch);
                }
                if (cmd.ClearKey && key is null && !LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(cmd.Url))
                    return Refusals.BadRequest(PutProviderEndpoint.ClearKeyRequiresLocalMessage);
                return ValidateOptionalKey(key) ?? WolverineContinue.NoProblems;
            }

            case ImageGenSetting.ChatGptAccount:
                if (!data.ChatGptAvailable)
                    return Refusals.BadRequest("Link and sign in to a ChatGPT account on the Providers page first.");
                return WolverineContinue.NoProblems;

            default:
                return Refusals.BadRequest(KindRefused);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/image-gen"), EmptyResponse]
    public static IStorageAction<ImageGenSetting> Put(
        PutImageGen cmd,
        [NotBody] PutImageGenData data,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        if (cmd.Kind == ImageGenView.Off)
        {
            if (data.ChatGptAvailable)
            {
                return Storage.Store(new ImageGenSetting
                {
                    Id = caller.OrgId,
                    Kind = ImageGenView.Off,
                    Disabled = true,
                    UpdatedAt = clock.GetUtcNow(),
                    UpdatedBy = caller.Id,
                });
            }
            return data.Existing is null ? Storage.Nothing<ImageGenSetting>() : Storage.Delete(data.Existing);
        }

        var setting = data.Existing ?? new ImageGenSetting { Id = caller.OrgId };
        var previousKind = data.Existing?.Kind;

        setting.Disabled = false;
        setting.Kind = cmd.Kind;
        setting.ProviderName = cmd.Kind == ImageGenSetting.Provider ? TrimOrNull(cmd.Provider) : null;
        setting.Url = cmd.Kind == ImageGenSetting.OpenAiCustom ? TrimOrNull(cmd.Url) : null;
        setting.Model = TrimOrNull(cmd.Model) ?? ImageGenSetting.DefaultModelFor(cmd.Kind);
        setting.DefaultSize = TrimOrNull(cmd.DefaultSize)?.ToLowerInvariant() ?? ImageGenSetting.DefaultSizeValue;
        setting.DefaultQuality = TrimOrNull(cmd.DefaultQuality)?.ToLowerInvariant() ?? ImageGenSetting.DefaultQualityValue;

        if (cmd.Kind is ImageGenSetting.Provider or ImageGenSetting.ChatGptAccount)
        {
            setting.ProtectedKey = null;
            setting.KeyLast4 = null;
        }
        else if (TrimOrNull(cmd.ApiKey) is { } key)
        {
            setting.ProtectedKey = protector.Protect(key);
            setting.KeyLast4 = ProviderDirectory.Last4(key);
        }
        else if (cmd.ClearKey || previousKind != cmd.Kind)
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
