using Marten;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's image generation setting for an admin. Never returns the API key or its encrypted form.
/// </summary>
public sealed record ImageGenView(
    string Kind,
    string? Provider,
    string? Url,
    string? Model,
    string DefaultSize,
    string DefaultQuality,
    bool KeySet,
    string? KeyLast4,
    DateTimeOffset? UpdatedAt)
{
    public const string Off = "off";
}

public static class AdminImageGenEndpoint
{
    public static Task<ImageGenSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ImageGenSetting>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/image-gen")]
    public static ImageGenView Get([NotBody] ImageGenSetting? setting) =>
        setting is null
            ? new ImageGenView(
                ImageGenView.Off,
                null,
                null,
                null,
                ImageGenSetting.DefaultSizeValue,
                ImageGenSetting.DefaultQualityValue,
                false,
                null,
                null)
            : new ImageGenView(
                setting.Kind,
                setting.ProviderName,
                setting.Url,
                setting.Model,
                setting.DefaultSize,
                setting.DefaultQuality,
                !string.IsNullOrEmpty(setting.ProtectedKey),
                setting.KeyLast4,
                setting.UpdatedAt);
}
