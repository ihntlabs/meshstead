using System.Diagnostics;
using Marten;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record TestImageGenRequest(
    string Kind,
    string? Provider,
    string? Url,
    string? ApiKey,
    string? Model,
    string? DefaultSize,
    string? DefaultQuality)
{
    public override string ToString() =>
        $"{nameof(TestImageGenRequest)} {{ Kind = {Kind}, Provider = {Provider}, Url = {Url}, Model = {Model} }}";
}

public sealed record ImageGenTestView(
    bool Ok,
    int? StatusCode,
    long LatencyMs,
    int? ImageBytes,
    string? MediaType,
    string? Error);

public static class TestImageGenEndpoint
{
    private const string TestPrompt = "A simple minimal blue circle on a plain white background";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(45);

    public static Task<ImageGenSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ImageGenSetting>(caller.OrgId, ct);

    public static ProblemDetails Validate(TestImageGenRequest? req)
    {
        if (req is null)
            return Refusals.BadRequest("Image generation test payload is required.");

        if (!ImageGenSetting.IsValidKind(req.Kind))
            return Refusals.BadRequest(PutImageGenEndpoint.KindRefused);

        var model = TrimOrNull(req.Model);
        if (model is not null)
        {
            if (model.Length > 128 || model.Any(c => c <= ' ' || c >= '\u007f'))
                return Refusals.BadRequest(PutImageGenEndpoint.BadModel);
            if (req.Kind == ImageGenSetting.Gemini
                && (model.Contains('/') || model.Contains('?') || model.Contains('#') || model.Contains("..", StringComparison.Ordinal)))
            {
                return Refusals.BadRequest(PutImageGenEndpoint.BadGeminiModel);
            }
        }

        if (TrimOrNull(req.DefaultSize) is { } size && !ImageGenSetting.SupportedSizes.Contains(size))
            return Refusals.BadRequest(PutImageGenEndpoint.BadSize);

        if (TrimOrNull(req.DefaultQuality) is { } quality && !ImageGenSetting.SupportedQualities.Contains(quality))
            return Refusals.BadRequest(PutImageGenEndpoint.BadQuality);

        if (req.Kind == ImageGenSetting.OpenAiCustom && !ValidServerAddress(req.Url))
            return Refusals.BadRequest(PutImageGenEndpoint.BadAddress);

        if (TrimOrNull(req.ApiKey) is { } key)
        {
            if (key.Length < SecretForms.MinLength)
                return Refusals.BadRequest(PutImageGenEndpoint.ShortKey);
            if (!key.All(c => c is > ' ' and < '\u007f'))
                return Refusals.BadRequest(PutImageGenEndpoint.KeyCharacters);
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/image-gen/test")]
    public static async Task<ImageGenTestView> Post(
        TestImageGenRequest req,
        [NotBody] ImageGenSetting? existing,
        [NotBody] Person caller,
        IEnumerable<IImageGenProvider> providers,
        IImageGenProviderResolver providerResolver,
        IChatGptImageGenAccess chatGptAccess,
        IImageGenTransport transport,
        ISecretProtector protector,
        TimeProvider clock,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (access, resolveError) = await ResolveAccessAsync(req, existing, caller.OrgId, providerResolver, chatGptAccess, protector, ct);
        if (access is null)
        {
            sw.Stop();
            return new ImageGenTestView(false, null, sw.ElapsedMilliseconds, null, null, resolveError);
        }

        var provider = providers.FirstOrDefault(p => p.Handles(req.Kind));
        if (provider is null)
        {
            sw.Stop();
            return new ImageGenTestView(false, null, sw.ElapsedMilliseconds, null, null, "No provider adapter handles this service kind.");
        }

        var model = TrimOrNull(req.Model) ?? ImageGenSetting.DefaultModelFor(req.Kind);
        var size = TrimOrNull(req.DefaultSize)?.ToLowerInvariant() ?? ImageGenSetting.DefaultSizeValue;
        var quality = TrimOrNull(req.DefaultQuality)?.ToLowerInvariant() ?? "low";
        if (req.Kind == ImageGenSetting.OpenAiCustom)
            quality = "auto";

        using var stalled = new CancellationTokenSource(TestTimeout, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, stalled.Token);
        try
        {
            var answer = await provider.GenerateAsync(new ImageGenRequest(TestPrompt, model, size, quality), access, transport.Create(), either.Token);
            sw.Stop();
            if (answer.Fault is null && answer.ImageBytes is { Length: > 0 } bytes && answer.MediaType is not null)
                return new ImageGenTestView(true, 200, sw.ElapsedMilliseconds, bytes.Length, answer.MediaType, null);

            var error = FormatError(answer.Fault ?? ImageGenFault.InvalidResponse, answer.Diagnostic, access.ApiKey);
            return new ImageGenTestView(false, answer.StatusCode, sw.ElapsedMilliseconds, null, null, error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stalled.IsCancellationRequested)
        {
            sw.Stop();
            return new ImageGenTestView(false, null, sw.ElapsedMilliseconds, null, null, "The image generation service timed out.");
        }
    }

    private static async Task<(ImageGenAccess? Access, string? Error)> ResolveAccessAsync(
        TestImageGenRequest req,
        ImageGenSetting? existing,
        Guid orgId,
        IImageGenProviderResolver providerResolver,
        IChatGptImageGenAccess chatGptAccess,
        ISecretProtector protector,
        CancellationToken ct)
    {
        switch (req.Kind)
        {
            case ImageGenSetting.Provider:
            {
                var name = TrimOrNull(req.Provider);
                if (name is null)
                    return (null, "Select an OpenAI-compatible model provider.");
                var resolved = await providerResolver.ResolveAsync(name, ct);
                if (!resolved.Found)
                    return (null, $"Provider '{name}' was not found.");
                if (!resolved.SupportedKind || string.IsNullOrWhiteSpace(resolved.BaseUrl))
                    return (null, $"Provider '{name}' must be an OpenAI-compatible provider with a base URL.");
                if (resolved.KeyUnreadable)
                    return (null, ProviderDirectory.UnreadableKey(name));
                return (new ImageGenAccess(resolved.BaseUrl, resolved.ApiKey), null);
            }

            case ImageGenSetting.OpenAi:
            case ImageGenSetting.Gemini:
            {
                var baseUrl = req.Kind == ImageGenSetting.Gemini ? ImageGenSetting.DefaultGeminiBaseUrl : ImageGenSetting.DefaultOpenAiBaseUrl;
                var supplied = TrimOrNull(req.ApiKey);
                if (supplied is not null)
                    return (new ImageGenAccess(baseUrl, supplied), null);
                if (existing is not null
                    && string.Equals(existing.Kind, req.Kind, StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(existing.ProtectedKey))
                {
                    if (protector.TryUnprotect(existing.ProtectedKey, out var storedKey) && !string.IsNullOrEmpty(storedKey))
                        return (new ImageGenAccess(baseUrl, storedKey), null);
                    return (null, "The stored API key could not be decrypted. Enter it again.");
                }
                return (null, PutImageGenEndpoint.NoKey);
            }

            case ImageGenSetting.OpenAiCustom:
            {
                var supplied = TrimOrNull(req.ApiKey);
                if (supplied is not null)
                    return (new ImageGenAccess(req.Url!.Trim(), supplied), null);
                if (existing is not null
                    && string.Equals(existing.Kind, ImageGenSetting.OpenAiCustom, StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(existing.ProtectedKey))
                {
                    if (protector.TryUnprotect(existing.ProtectedKey, out var storedKey) && !string.IsNullOrEmpty(storedKey))
                        return (new ImageGenAccess(req.Url!.Trim(), storedKey), null);
                    return (null, "The stored API key could not be decrypted. Enter it again.");
                }
                return (new ImageGenAccess(req.Url!.Trim(), null), null);
            }

            case ImageGenSetting.ChatGptAccount:
            {
                if (!await chatGptAccess.IsAvailableAsync(orgId, ct))
                    return (null, "No linked ChatGPT account is available. Sign in on the Providers page.");
                return (new ImageGenAccess(ImageGenSetting.DefaultChatGptImagesUrl, null, orgId), null);
            }

            default:
                return (null, PutImageGenEndpoint.KindRefused);
        }
    }

    private static string FormatError(ImageGenFault fault, string? diagnostic, string? apiKey)
    {
        var prefix = fault switch
        {
            ImageGenFault.KeyRefused => "Authentication failed (key refused).",
            ImageGenFault.Limit => "Rate or quota limit reached.",
            ImageGenFault.ContentFiltered => "Request blocked by safety policy.",
            ImageGenFault.BadRequest => "Provider rejected the request.",
            ImageGenFault.Down => "Could not reach the image generation service.",
            _ => "Invalid response from image generation service.",
        };
        if (string.IsNullOrWhiteSpace(diagnostic))
            return prefix;

        var safe = diagnostic.Trim();
        if (!string.IsNullOrEmpty(apiKey) && apiKey.Length >= SecretForms.MinLength)
            safe = safe.Replace(apiKey, "[redacted]", StringComparison.Ordinal);

        return $"{prefix} {safe}";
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
